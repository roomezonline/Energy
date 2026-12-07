#ifndef WIFI_CONFIG_MANAGER_H
#define WIFI_CONFIG_MANAGER_H

#include <Arduino.h>
#include <WiFi.h>
#include <DNSServer.h>
#include <Preferences.h>
#include <nvs.h>
#include <esp_wifi.h>
#include <vector>
#include "global.h"
#include "energy_data.h"
#include "config_manager.h"
#include "outage_buffer.h"
#include "energy_tracker.h"
#include "ota_updater.h"
#include "web_dashboard.h"
#include "phase_combiner.h"

extern ConfigManager configManager;
extern OutageBuffer  outageBuffer;
extern EnergyTracker energyTracker;
extern OTAUpdater    otaUpdater;
extern PhaseCombiner combiner;
extern OledDisplay   oledDisplay;

// ============================================================
struct StoredNetwork {
    String ssid;
    String password;
    bool lastConnected = false;
};

// Streams a large HTTP body to the client in ~1 KB chunks instead of building it in one
// String. The dashboard page is ~60 KB; assembling it in a single String and then copying
// it into the response header String needed 2-3 full copies (~180 KB) at once. On a live
// ESP32 that fails: the allocation returns nothing, the response String ends up empty and
// the socket is closed without a single byte ("This page isn't working" / ERR_EMPTY_RESPONSE).
// A ChunkedSink keeps only one small buffer, so page size no longer matters.
class ChunkedSink {
public:
    explicit ChunkedSink(WiFiClient& c) : _c(c) { _buf.reserve(kChunk + 64); }

    ChunkedSink& operator+=(const String& s) { append(s.c_str(), s.length()); return *this; }
    ChunkedSink& operator+=(const char* s)   { append(s, s ? strlen(s) : 0); return *this; }
    ChunkedSink& operator+=(char c)          { append(&c, 1); return *this; }

    // True once the peer stopped accepting data. Callers must stop building the page:
    // a backgrounded/closed browser tab used to make write() block for seconds per
    // chunk, which looked exactly like the whole meter hanging.
    bool failed() const { return _failed; }

    // Terminates the chunked body (last-chunk + empty trailer).
    void finish() {
        if (_failed) return;
        flush();
        if (!_failed) _c.print("0\r\n\r\n");
    }

private:
    static const size_t kChunk = 1024;
    WiFiClient& _c;
    String _buf;
    bool _failed = false;

    void append(const char* p, size_t n) {
        if (_failed || !p || n == 0) return;
        _buf.concat(p, (unsigned int)n);
        if (_buf.length() >= kChunk) flush();
    }

    void flush() {
        if (_failed) return;
        size_t n = _buf.length();
        if (n == 0) return;
        // One write per chunk (size line + body + CRLF in a single TCP segment).
        // Sending those three parts separately stalled ~650 ms per chunk waiting for a
        // delayed ACK, turning a 37 KB page into a 24 s load.
        String frame;
        frame.reserve(n + 12);
        frame += String((unsigned int)n, HEX);
        frame += "\r\n";
        frame += _buf;
        frame += "\r\n";
        _buf = "";
        if (!_c.connected()) { _failed = true; return; }
        size_t sent = _c.write((const uint8_t*)frame.c_str(), frame.length());
        if (sent != frame.length()) _failed = true;
    }
};

// ============================================================
class WiFiConfigManager {
public:
    WiFiConfigManager() {}

    bool begin() {
        LOGD("\n--- WiFiConfigManager ---");

        _instance = this;
        WiFi.onEvent(_onWiFiEvent);

        // Disable internal auto-reconnect so WE control when to retry
        WiFi.setAutoReconnect(false);

        // The Arduino default refuses anything below WPA2 when a password is set, so an
        // older router (WPA/TKIP) or a WEP/open AP silently never associates. Accept
        // whatever the AP offers and let the driver negotiate.
        WiFi.setMinSecurity(WIFI_AUTH_OPEN);

        // Keep the driver's STA/AP config in RAM instead of NVS. By default every
        // WiFi.begin() writes the credentials to the 20 KB "nvs" partition; after enough
        // attempts that partition fragments, esp_wifi_set_config() starts failing with
        // ESP_ERR_NVS_NOT_ENOUGH_SPACE (0x1105) and WiFi.begin() refuses every network
        // without ever reaching the radio. Credentials live in our own "wificfg" list, so
        // the driver does not need to persist anything.
        esp_wifi_set_storage(WIFI_STORAGE_RAM);

        _loadNetworks();

        // Start in the mode the board lives in. With a saved network that is CLIENT:
        // publishing is the job, and the first publish must happen within seconds of a
        // reboot. Without one there is nothing to connect to, so the setup AP comes up.
        if (_networks.empty()) {
            _serverRequested = true;
            enterServerMode();
        } else {
            _serverRequested = false;
            enterClientMode();
        }
        return WiFi.status() == WL_CONNECTED;
    }

    void loop() {
        if (_mode == NET_CLIENT) {
            _pollConnect();
            // The read-only log page lives on the station interface. Bind it only once
            // DHCP has given us an address, and drop it when the link dies, so a stale
            // listening socket never survives a reconnect. No AP, no DNS and no settings
            // UI is started here: this is one GET-only endpoint on the existing link.
            if (_connected && !_serverEnabled) {
                _server.begin();
                _serverEnabled = true;
                LOGF("[WIFI] Log page: http://%s/ (read-only, client mode)\n", _localIP.c_str());
            } else if (!_connected && _serverEnabled) {
                _server.stop();
                _serverEnabled = false;
            }
        } else if (_portalActive) {
            _dns.processNextRequest();
        }
        _handleClient();   // no-op until the mode that owns the server has it open
    }

    bool isConnected() {
        // We trust the event-driven state machine over WiFi.status() polling
        return _staState == STA_CONNECTED;
    }
    String getIP() const { return _localIP; }
    bool isPortalActive() const { return _portalActive; }

    /// True when the setup AP (Paishgar-Setup / 192.168.4.1) is broadcasting.
    bool isApActive() const { return _apOn; }

    /// True while the local configuration page is being served on port 80.
    bool isServerEnabled() const { return _serverEnabled; }

    /// millis() of the last HTTP request of any kind (diagnostics only; it no longer
    /// keeps the panel awake or the server on — see the exclusive-mode rule below).
    unsigned long lastHttpRequestMs() const { return _lastHttpRequestMs; }

    /// True once after someone opened/refreshed the web dashboard. Kept for diagnostics:
    /// the panel is NOT woken by page activity any more, only by the standby pin.
    bool consumeUiActivity() {
        bool seen = _uiActivity;
        _uiActivity = false;
        return seen;
    }
    void setLiveDataRef(EnergyData* ref) { _liveDataRef = ref; }
    int getStaState() const { return _staState; }
    String getConnectingSsid() const { return _connectingSsid; }

    // ================ Exclusive network modes ================
    //
    // The two interfaces never run at the same time (see the header comment in global.h
    // and enterClientMode/enterServerMode below). The main loop only states the intent;
    // applyNetMode() performs the (radio-restarting) switch when it actually changes.

    enum NetMode { NET_NONE = 0, NET_CLIENT, NET_SERVER };

    NetMode getNetMode() const { return _mode; }
    bool isClientMode() const { return _mode == NET_CLIENT; }
    bool isServerMode() const { return _mode == NET_SERVER; }
    bool hasSavedNetworks() const { return !_networks.empty(); }

    /// The operator asked for the local page (standby pin pressed).
    void requestServerMode() { _serverRequested = true; }

    /// The panel went back to standby: publishing has priority again.
    void requestClientMode() { _serverRequested = false; }

    /// Ask for a full radio restart, performed on the next _pollConnect() pass (main
    /// loop, never the Wi-Fi event task). Used after a publish attempt got stuck on a
    /// dead socket: the TCP/TLS stack can stay wedged, and only a fresh interface makes
    /// the next attempt clean. While in server mode the flag simply waits for client mode.
    void requestRadioReset() { _needHardReset = true; }

    /// Applies the requested mode. Cheap when nothing changed: a switch restarts the
    /// radio, so it only happens on a real change of intent.
    void applyNetMode() {
        if (_pendingModeSwitch) return;   // /api/connect is still writing its reply
        const bool wantServer = _serverRequested || _networks.empty();
        if (wantServer) { if (_mode != NET_SERVER) enterServerMode(); }
        else            { if (_mode != NET_CLIENT) enterClientMode(); }
    }

    /// One-shot result of the last operator-initiated connect. The setup AP is already
    /// off by then, so the sketch shows this on the OLED instead of the browser.
    bool consumeConnectResult(bool& ok, String& ssid, String& detail) {
        if (!_connectResultPending) return false;
        _connectResultPending = false;
        ok     = _connectResultOk;
        ssid   = _connectResultSsid;
        detail = _connectResultDetail;
        return true;
    }

private:
    enum WiFiState { STA_IDLE, STA_CONNECTING, STA_CONNECTED, STA_DISCONNECTED };

    // One attempt gets this long to associate + get an IP. 12 s is measured on this
    // site: association is 1-3 s, DHCP another 1-4 s, and a congested 2.4 GHz link
    // occasionally needs 8 s. Shorter windows caused "connected but no IP" failures.
    static const unsigned long kConnectTimeoutMs = 12000;

    std::vector<StoredNetwork> _networks;
    bool _connected = false;
    bool _portalActive = false;
    bool _apOn = false;              // setup AP currently broadcasting
    bool _serverEnabled = false;     // local HTTP server bound to port 80
    unsigned long _lastHttpRequestMs = 0;
    String _localIP;
    bool _uiActivity = false;     // set by a dashboard page request, consumed by loop()

    // ---- Exclusive mode state ----
    NetMode _mode = NET_NONE;
    bool _serverRequested = false;      // operator intent (standby pin / no saved network)
    bool _pendingModeSwitch = false;    // /api/connect: switch to client after the reply
    int  _failsSinceReset = 0;          // consecutive failures -> hard radio reset
    volatile bool _needHardReset = false;   // raised by the event task, performed in loop

    // Operator-initiated connect result, shown on the OLED after the AP is switched off.
    bool   _connectResultPending = false;
    bool   _connectResultOk = false;
    String _connectResultSsid;
    String _connectResultDetail;
    String _operatorConnectSsid;

    WiFiState _staState = STA_IDLE;
    String _connectingSsid;
    unsigned long _connectStart = 0;
    unsigned long _connectTimeout = 0;
    unsigned long _lastFailTime = 0;
    int _connectRetryCount = 0;

    EnergyData* _liveDataRef = nullptr;

    DNSServer _dns;
    WiFiServer _server{80};
    String _currentRequest;
    bool _streamed = false;   // true when a handler already wrote the response itself
    // Re-entrancy guard: _handleClient() is also called from the WiFi-scan wait loop.
    // Without this, a client that keeps requesting /api/scan while a scan is running
    // nests one handler inside another until the stack is gone.
    bool _inHttp = false;
    String _requestPath;
    String _requestMethod;
    String _postBody;
    uint8_t _lastDisconnectReason = 0;  // stores WiFi.reasonCode() on failure

    // A manual "Save & Connect" must always win over an attempt that is already in
    // flight. When we abort that attempt ourselves the ESP still queues a DISCONNECTED
    // event for the OLD network; if we honoured it we would immediately mark the fresh
    // attempt as failed (that is what kept the portal stuck on the dead network).
    // While this timestamp is in the future such self-inflicted events are ignored.
    unsigned long _suppressDisconnectUntil = 0;

    // Set by the WiFi event task when the driver acknowledges a disconnect, so a new
    // attempt can wait for the old one to finish tearing down before calling
    // esp_wifi_connect() (which otherwise returns ESP_ERR_WIFI_STATE silently).
    volatile bool _staDisconEvent = false;

    // True between "associated with AP" and "got IP", to report DHCP problems clearly.
    bool _associated = false;

    // Last network the operator saved. Used as a fallback when no successful connection
    // has been recorded yet; it is NOT a promise that the network works.
    String _preferredSsid;

    // Last network that actually completed association + DHCP. This is the one always
    // tried first (boot, disconnect, retry); only when it is gone/unreachable do the
    // other saved networks get their turn. Persisted separately from _preferredSsid so a
    // newly saved, never-tested network can never outrank the last working one.
    String _lastGoodSsid;

    // Singleton pointer for static event handler
    static WiFiConfigManager* _instance;
    static void _onWiFiEvent(WiFiEvent_t event, WiFiEventInfo_t info) {
        if (!_instance) return;
        switch (event) {
            case ARDUINO_EVENT_WIFI_STA_GOT_IP:
                _instance->_handleGotIP();
                break;
            case ARDUINO_EVENT_WIFI_STA_CONNECTED:
                // Associated with an AP but no DHCP answer yet. Remembered so a timeout
                // can report "connected but no IP" instead of a vague "no answer".
                _instance->_associated = true;
                LOGF("[WIFI] Associated with %s, waiting for IP\n", WiFi.SSID().c_str());
                break;
            case ARDUINO_EVENT_WIFI_STA_DISCONNECTED:
                _instance->_handleDisconnect(info.wifi_sta_disconnected.reason,
                                             info.wifi_sta_disconnected.ssid,
                                             info.wifi_sta_disconnected.ssid_len);
                break;
            default:
                break;
        }
    }

    void _handleGotIP() {
        LOGF("[WIFI] Got IP: %s\n", WiFi.localIP().toString().c_str());
        _staState = STA_CONNECTED;
        _connected = true;
        _associated = false;
        _localIP = WiFi.localIP().toString();
        _connectRetryCount = 0;
        _failsSinceReset = 0;
        _connectTimeout = 0;

        // Re-assert full power now that the driver is up and associated: its default
        // modem sleep must never come back, because standby is display-only and the
        // meter has to keep publishing and serving the web UI.
        WiFi.setSleep(false);

        _markLastConnected(WiFi.SSID());
        _noteConnectResult(true, WiFi.SSID(), _localIP);
        LOGF("[WIFI] Connected to %s (%s)\n", WiFi.SSID().c_str(), _localIP.c_str());
    }

    // reason comes from the driver; evSsid/evLen identify which network dropped. The
    // SSID lets us tell a stale event (the attempt we just aborted) apart from a real
    // failure of the new one — a time window alone would swallow fast auth failures.
    void _handleDisconnect(uint8_t reason, const uint8_t* evSsid, uint8_t evLen) {
        _staDisconEvent = true;   // the driver acknowledged our disconnect request
        _associated = false;

        String ev;
        for (uint8_t i = 0; i < evLen && i < 32; i++) {
            char c = (char)evSsid[i];
            if (c == 0) break;
            ev += c;
        }

        bool stale = false;
        if ((long)(millis() - _suppressDisconnectUntil) < 0) {
            if (ev.length() == 0 || ev != _connectingSsid) stale = true;
        }
        if (stale) {
            LOGF("[WIFI] Ignoring stale disconnect event for %s (reason %d)\n",
                 ev.length() ? ev.c_str() : "?", reason);
            return;
        }

        _lastDisconnectReason = reason;
        _lastFailTime = millis();
        _connected = false;

        if (_staState == STA_CONNECTED) {
            LOGF("[WIFI] Connection lost (reason %d)\n", reason);
            // Start over from the preferred network after a short pause: an AP that
            // keeps accepting and dropping us must not become a busy reconnect loop.
            _connectRetryCount = 1;
            _countFailure();
        } else if (_staState == STA_CONNECTING) {
            LOGF("[WIFI] Connection to %s failed (reason %d)\n", _connectingSsid.c_str(), reason);
            const String failed = _connectingSsid;
            _connectingSsid = "";
            _connectRetryCount++;
            _noteConnectResult(false, failed, "reason " + String((int)reason));
            _countFailure();
        }
        _staState = STA_DISCONNECTED;
    }

    // ================ Exclusive mode switches ================

    // Puts the radio in station-only mode with full power and no persistence. Called
    // after every mode change, because a mode switch restarts the driver and silently
    // drops setSleep()/txpower — the default modem sleep then comes back and the link
    // dies whenever the display sleeps.
    void _applyClientRadio() {
        WiFi.mode(WIFI_STA);
        delay(40);
        WiFi.setSleep(false);
        WiFi.setTxPower(WIFI_POWER_19_5dBm);
        WiFi.setAutoReconnect(false);
        WiFi.setMinSecurity(WIFI_AUTH_OPEN);
        esp_wifi_set_storage(WIFI_STORAGE_RAM);
    }

    void enterClientMode() {
        if (_mode == NET_CLIENT) return;
        _mode = NET_CLIENT;
        _serverRequested = false;

        // Stop the settings page and the setup network, then remove the AP interface.
        // WiFi.mode(WIFI_STA) is what really deletes the AP netif (and with it the
        // second default route). Never softAPdisconnect(false): in this core that only
        // renames the AP to "ESP_xxxxxx" instead of switching it off.
        //
        // The HTTP server is restarted later by loop() as the GET-only log endpoint once
        // DHCP has given the station an address; nothing about the settings UI survives.
        if (_portalActive) { _dns.stop(); _portalActive = false; }
        if (_serverEnabled) { _server.stop(); _serverEnabled = false; }
        _apOn = false;

        _applyClientRadio();

        // STA_DISCONNECTED, not STA_IDLE: _pollConnect() starts an attempt only from
        // DISCONNECTED, so IDLE here meant "client mode, but never connect". That was
        // the regression that made the board live in server mode only: the AP worked,
        // nothing was ever published, at boot and after every standby wake.
        _staState = STA_DISCONNECTED;
        _connected = false;
        _associated = false;
        _localIP = "";
        _connectRetryCount = 0;     // ladder from zero -> _retryDelayMs() == 0
        _failsSinceReset = 0;
        _lastFailTime = 0;          // _pollConnect starts an attempt on the next pass

        LOGD("[WIFI] CLIENT mode: station only - AP and settings page OFF (log page starts after DHCP)\n");
    }

    void enterServerMode() {
        if (_mode == NET_SERVER) return;
        const bool firstStart = (_mode == NET_NONE);
        _mode = NET_SERVER;
        _serverRequested = true;

        // The HTTP server may already be running as the client-mode log endpoint. Stop
        // it here so it is re-bound after softAP() and the full settings UI is served on
        // the setup AP instead of the restricted log view.
        if (_serverEnabled) { _server.stop(); _serverEnabled = false; }

        // Tear the station link down completely: no association, no DHCP lease, no
        // route. The STA interface itself stays enabled because the page's network scan
        // needs it (WiFiScanClass::scanNetworks() calls enableSTA(true) anyway, and
        // toggling it would restart the radio in the middle of the scan and drop the AP).
        // It carries no credentials and auto-reconnect is off, so it never associates.
        _suppressDisconnectUntil = millis() + 700;
        _connectingSsid = "";
        _staState = STA_IDLE;
        _connected = false;
        _associated = false;
        _localIP = "";

        // Coming from client mode: drop the live link while its interface still exists.
        if (!firstStart) WiFi.disconnect(false, true);

        // softAP() enables AP+STA and installs the SSID/password in ONE call. Calling
        // WiFi.mode(WIFI_AP_STA) separately would let the driver beacon its factory name
        // ("ESP_xxxxxx", built from the AP MAC) for a moment before softAP() renames it —
        // that is the phantom network seen in the scan list.
        WiFi.softAPConfig(IPAddress(192, 168, 4, 1), IPAddress(192, 168, 4, 1), IPAddress(255, 255, 255, 0));
        if (!_apOn) {
            WiFi.softAP(AP_SSID.c_str(), AP_PASSWORD.length() > 0 ? AP_PASSWORD.c_str() : nullptr, 6);
        }

        // Now the station interface exists, so any credentials an older firmware left in
        // NVS can be erased: the driver must not be able to associate on its own.
        if (firstStart) WiFi.disconnect(false, true);

        delay(80);
        WiFi.setSleep(false);
        WiFi.setTxPower(WIFI_POWER_19_5dBm);
        WiFi.setAutoReconnect(false);
        esp_wifi_set_storage(WIFI_STORAGE_RAM);
        _apOn = true;

        if (!_portalActive) { _dns.start(53, "*", IPAddress(192, 168, 4, 1)); _portalActive = true; }
        if (!_serverEnabled) { _server.begin(); _serverEnabled = true; }

        LOGF("[WIFI] SERVER mode: AP '%s' on 192.168.4.1 - station link OFF\n", AP_SSID.c_str());
    }

    // Full radio restart. Three failures in a row usually mean the driver itself is
    // wedged: every later begin() returns ESP_ERR_WIFI_STATE without ever touching the
    // radio, and no amount of retrying fixes it. WIFI_OFF releases the interfaces and
    // the TCP/IP netifs; coming back up in WIFI_STA alone guarantees a clean start.
    void _hardRadioReset() {
        LOGD("[WIFI] Hard radio reset (3 consecutive failures)\n");
        WiFi.disconnect(true, true);
        WiFi.mode(WIFI_OFF);
        delay(250);
        _applyClientRadio();
        _staDisconEvent = false;
        _suppressDisconnectUntil = millis() + 700;
        // DISCONNECTED, not IDLE: the ladder must resume on the next pass. Leaving it
        // IDLE stopped every retry after the third failure - the radio came back up
        // clean and then sat there without a single connection attempt.
        _staState = STA_DISCONNECTED;
        _connected = false;
        _associated = false;
        _localIP = "";
    }

    // Called for every failed attempt. Advances the retry ladder; every third
    // consecutive failure asks for a hard radio reset, which _pollConnect performs
    // (never from here: restarting the radio from the Wi-Fi event task can deadlock).
    void _countFailure() {
        if (++_failsSinceReset >= 3) {
            _failsSinceReset = 0;
            _needHardReset = true;
        }
    }

    // Records the outcome of an operator-initiated connect (POST /api/connect) so the
    // sketch can show it on the OLED. Automatic retries are ignored on purpose.
    void _noteConnectResult(bool ok, const String& ssid, const String& detail) {
        if (_operatorConnectSsid.length() == 0 || ssid != _operatorConnectSsid) return;
        _connectResultOk     = ok;
        _connectResultSsid   = ssid;
        _connectResultDetail = detail;
        _connectResultPending = true;
        _operatorConnectSsid = "";
    }

    void _noteFailure(uint8_t reason, const String& failedSsid) {
        _lastDisconnectReason = reason;
        _lastFailTime = millis();
        _connectRetryCount++;
        _staState = STA_DISCONNECTED;
        _connected = false;
        _associated = false;
        _noteConnectResult(false, failedSsid, "reason " + String((int)reason));
        _countFailure();
    }

    // 2 s, 4 s, 8 s, then a steady 10 s. Quick enough to ride out a router reboot,
    // slow enough that a wrong password does not hammer the radio.
    unsigned long _retryDelayMs() const {
        if (_connectRetryCount <= 0) return 0;
        unsigned long d = 2000UL << (_connectRetryCount > 3 ? 3 : (_connectRetryCount - 1));
        return d > 10000UL ? 10000UL : d;
    }

    // Starts an attempt on the best candidate: the last network that actually worked
    // first, then the others in order. Each failed attempt advances the rotation.
    bool _connectPreferred() {
        const size_t n = _networks.size();
        if (n == 0) return false;
        const size_t base = _preferredIndex();
        const size_t idx = (base + (_connectRetryCount > 0 ? ((size_t)(_connectRetryCount - 1) % n) : 0)) % n;
        StoredNetwork& net = _networks[idx];
        LOGF("[WIFI] Client attempt %d -> %s\n", _connectRetryCount + 1, net.ssid.c_str());
        return _beginConnectAsync(net.ssid, net.password, kConnectTimeoutMs);
    }

    // ================ Async Connect ================

    // Begin async connection — register event handler, call WiFi.begin(), return immediately.
    // Success/failure delivered via event handlers. Call _pollConnect() periodically.
    //
    // force=true is used for explicit operator requests: it aborts an attempt for another
    // network (or a stale attempt for the same one) instead of being silently ignored.
    bool _beginConnectAsync(const String& ssid, const String& password,
                            unsigned long timeoutMs, bool force = false) {
        if (ssid.length() == 0) return false;

        if (_staState == STA_CONNECTING && !force) {
            LOGF("[WIFI] Already connecting to %s, ignoring %s\n", _connectingSsid.c_str(), ssid.c_str());
            return false;
        }

        if (force && _staState != STA_DISCONNECTED && _staState != STA_IDLE) {
            LOGF("[WIFI] Pre-empting %s — switching to %s\n", _connectingSsid.c_str(), ssid.c_str());
        }

        // Always tear the old attempt down and WAIT for the driver to acknowledge it.
        // Calling esp_wifi_connect() while the previous attempt is still tearing down
        // returns ESP_ERR_WIFI_STATE; WiFi.begin() then fails without producing any
        // event, and the portal sits on "no answer/timeout" forever.
        //
        // The target is cleared BEFORE the disconnect so the teardown event that the
        // driver emits for the old network is recognised as ours and ignored.
        String previous = _connectingSsid;
        _connectingSsid = "";
        _staState = STA_DISCONNECTED;
        _suppressDisconnectUntil = millis() + 700;
        _staDisconEvent = false;
        WiFi.disconnect(false, false);
        {
            unsigned long t0 = millis();
            while (!_staDisconEvent && (millis() - t0) < 500) delay(5);
        }
        if (previous.length()) delay(10);

        LOGF("[WIFI] Connecting to [%s] ...\n", ssid.c_str());

        // Reset to DHCP so a leftover static config cannot block the new network.
        WiFi.config(INADDR_NONE, INADDR_NONE, INADDR_NONE);

        // Publish the target BEFORE begin() so a fast disconnect event is matched
        // against the correct SSID (and not mistaken for the old attempt).
        _staState = STA_CONNECTING;
        _connectingSsid = ssid;
        _connectStart = millis();
        _connectTimeout = timeoutMs;
        _lastDisconnectReason = 0;
        _associated = false;

        wl_status_t st = WiFi.begin(ssid.c_str(), password.c_str());
        if (st == WL_CONNECT_FAILED) {
            // The driver was still busy. One hard retry with a settle delay usually wins.
            LOGF("[WIFI] begin() refused for %s, retrying after reset\n", ssid.c_str());
            _suppressDisconnectUntil = millis() + 700;
            WiFi.disconnect(false, false);
            delay(250);
            st = WiFi.begin(ssid.c_str(), password.c_str());
        }
        if (st == WL_CONNECT_FAILED) {
            // Last resort: the driver's stored AP config can be the thing it keeps
            // refusing. Clear it and try once more. (Toggling the STA interface would
            // restart the radio and drop the configuration AP, so it is avoided.)
            LOGF("[WIFI] Still refusing %s — clearing the driver's AP config and retrying\n", ssid.c_str());
            _suppressDisconnectUntil = millis() + 700;
            _staDisconEvent = false;
            WiFi.disconnect(false, true);
            delay(300);
            st = WiFi.begin(ssid.c_str(), password.c_str());
        }
        if (st == WL_CONNECT_FAILED) {
            LOGF("[WIFI] Could not start a connection to %s\n", ssid.c_str());
            _connectingSsid = "";
            _noteFailure(255, ssid);
            return false;
        }
        return true;
    }

    // Must be called from loop() while in client mode — handles timeout + retry.
    void _pollConnect() {
        // Deferred hard reset (see _countFailure): done here, on the main loop, never in
        // the Wi-Fi event task.
        if (_needHardReset) {
            _needHardReset = false;
            _hardRadioReset();
            _lastFailTime = millis();
            return;
        }

        if (_staState == STA_CONNECTING) {
            // Safety net: never depend on the GOT_IP event alone. If the driver is
            // already connected with an address, adopt it (events can be missed when
            // the radio is busy).
            uint32_t ip = (uint32_t)WiFi.localIP();
            if (WiFi.status() == WL_CONNECTED && ip != 0) {
                _handleGotIP();
                return;
            }
            if (_connectTimeout > 0 && millis() - _connectStart >= _connectTimeout) {
                LOGF("[WIFI] Connection to %s timed out (%lums)\n", _connectingSsid.c_str(), _connectTimeout);
                WiFi.disconnect(false, false);
                // Prefer the driver's own verdict over a generic timeout: it is set even
                // when the event never reached our handler.
                wl_status_t ws = WiFi.status();
                uint8_t reason;
                if (ws == WL_CONNECT_FAILED)        reason = 15;   // auth failure
                else if (ws == WL_NO_SSID_AVAIL)    reason = 201;  // not in range
                else if (ws == WL_CONNECTION_LOST)  reason = 200;
                // 254 = associated but DHCP never answered; 255 = no association at all.
                else reason = _associated ? 254 : 255;
                const String failed = _connectingSsid;
                _connectingSsid = "";
                _noteFailure(reason, failed);
            }
            return;
        }

        // Retry ladder with rotation: the last network that actually worked is tried
        // first, the others take turns after each failure, and every third consecutive
        // failure restarts the radio (see _noteFailure).
        //
        // IDLE is accepted on purpose: it is the state the mode switch leaves behind, and
        // treating it as "nothing to do" was what silently disabled reconnection. With
        // this guard a single stale state value can no longer stop the ladder.
        if ((_staState == STA_DISCONNECTED || _staState == STA_IDLE) && !_networks.empty()) {
            if (_lastFailTime == 0 || millis() - _lastFailTime >= _retryDelayMs()) {
                _connectPreferred();
            }
        }
    }

    // Index of the network that should be tried first: the last one that actually
    // connected, then the last operator-saved one, then whatever is first.
    size_t _preferredIndex() const {
        if (_lastGoodSsid.length() > 0) {
            for (size_t i = 0; i < _networks.size(); i++)
                if (_networks[i].ssid == _lastGoodSsid) return i;
        }
        if (_preferredSsid.length() > 0) {
            for (size_t i = 0; i < _networks.size(); i++)
                if (_networks[i].ssid == _preferredSsid) return i;
        }
        return 0;
    }

    // ================ Persistence ================
    //
    // The whole list lives in ONE NVS key ("list") as "ssid\tpassword\n...". The older
    // layout used a "count" key plus one key per field, so a delete rewrote many keys; if
    // the device reset half-way through the write (or the namespace had no room left) some
    // keys kept their old values and the deleted network came back after the reboot.
    // A single blob write is atomic, and it is read back to prove it really landed.
    static String _encodeField(const String& in) {
        String out;
        out.reserve(in.length() + 8);
        for (size_t i = 0; i < in.length(); i++) {
            char c = in[i];
            if (c == '%')       out += "%25";
            else if (c == '\t') out += "%09";
            else if (c == '\n') out += "%0A";
            else if (c == '\r') out += "%0D";
            else                out += c;
        }
        return out;
    }

    static String _decodeField(const String& in) {
        String out;
        out.reserve(in.length());
        for (size_t i = 0; i < in.length(); i++) {
            if (in[i] == '%' && i + 2 < in.length()) {
                char hex[3] = { in[i + 1], in[i + 2], 0 };
                out += (char)strtol(hex, nullptr, 16);
                i += 2;
            } else {
                out += in[i];
            }
        }
        return out;
    }

    static void _removeLegacyKeys(Preferences& prefs) {
        if (prefs.isKey("count")) prefs.remove("count");
        for (int i = 0; i < MAX_SAVED_NETWORKS; i++) {
            String base = "s" + String(i);
            String ks = base + "_s", kp = base + "_p", kl = base + "_l";
            if (prefs.isKey(ks.c_str())) prefs.remove(ks.c_str());
            if (prefs.isKey(kp.c_str())) prefs.remove(kp.c_str());
            if (prefs.isKey(kl.c_str())) prefs.remove(kl.c_str());
        }
    }

    // Writes the blob and proves it by reading it back. Returns false on any mismatch.
    // `which` receives the name of the first field that did not read back, so the log
    // says exactly what is wrong instead of a bare byte count.
    bool _writeList(Preferences& prefs, const String& blob, const char** which = nullptr) {
        if (which) *which = "";
        prefs.putString("list", blob);
        prefs.putString("pref", _preferredSsid);
        prefs.putString("lastGood", _lastGoodSsid);
        String back = prefs.getString("list", "");
        String prefBack = prefs.getString("pref", "");
        String lastBack = prefs.getString("lastGood", "");
        if (back == blob && prefBack == _preferredSsid && lastBack == _lastGoodSsid) {
            _removeLegacyKeys(prefs);
            return true;
        }
        if (which) {
            if (back != blob)                  *which = "list";
            else if (prefBack != _preferredSsid) *which = "pref";
            else                                *which = "lastGood";
        }
        LOGF("[WIFI] Read-back mismatch on '%s': wrote %u bytes, got %u back\n",
             which ? *which : "?", (unsigned)blob.length(), (unsigned)back.length());
        return false;
    }

    bool _persistNetworks() {
        String blob;
        blob.reserve(64 + _networks.size() * 48);
        for (size_t i = 0; i < _networks.size(); i++) {
            if (i) blob += '\n';
            blob += _encodeField(_networks[i].ssid);
            blob += '\t';
            blob += _encodeField(_networks[i].password);
        }

        Preferences prefs;
        if (!prefs.begin("wificfg", false)) {
            LOGF("[WIFI] NVS namespace unavailable - network list NOT saved\n");
            return false;
        }

        const char* which = "";
        bool ok = _writeList(prefs, blob, &which);

        // A mismatch on `pref`/`lastGood` while `list` itself round-trips cleanly is not a
        // flash fault: those two are only ordering hints. Wiping the namespace in that
        // case used to delete a perfectly good network list for no reason.
        if (!ok && strcmp(which, "list") != 0) {
            LOGF("[WIFI] Network list is intact; ordering hint '%s' not persisted\n", which);
            ok = true;
        }

        if (!ok) {
            // Self-heal: the list itself cannot be written back. This namespace holds
            // nothing but the network list, so dropping it is safe. A full/fragmented NVS
            // is the usual reason a delete would not stick.
            LOGF("[WIFI] Network list write failed - clearing the wificfg namespace and retrying\n");
            prefs.clear();
            ok = _writeList(prefs, blob);
        }
        prefs.end();

        if (!ok) LOGF("[WIFI] Network list NOT saved - check the NVS free entries\n");
        return ok;
    }

    // Puts the best candidate at index 0. Priority:
    //   1. the last network that actually connected (persisted as "lastGood")
    //   2. a legacy lastConnected flag (firmware before this version)
    //   3. the last operator-saved network ("pref")
    //   4. whatever is first
    // Re-applied on every boot, so a newly saved but never-tested network can never
    // permanently outrank the network that is known to work.
    void _applyPreferredOrder() {
        if (_networks.empty()) { _preferredSsid = ""; _lastGoodSsid = ""; return; }
        if (_networks.size() == 1) {
            _preferredSsid = _networks[0].ssid;
            if (_lastGoodSsid != _preferredSsid) _lastGoodSsid = "";
            return;
        }

        auto indexOf = [&](const String& ssid) -> int {
            for (size_t i = 0; i < _networks.size(); i++)
                if (_networks[i].ssid == ssid) return (int)i;
            return -1;
        };

        if (_lastGoodSsid.length() && indexOf(_lastGoodSsid) < 0) {
            LOGF("[WIFI] Last working network '%s' is no longer saved\n", _lastGoodSsid.c_str());
            _lastGoodSsid = "";
        }

        int chosen = -1;
        if (_lastGoodSsid.length()) chosen = indexOf(_lastGoodSsid);

        if (chosen < 0) {
            for (size_t i = 0; i < _networks.size(); i++)
                if (_networks[i].lastConnected) {
                    chosen = (int)i;
                    _lastGoodSsid = _networks[i].ssid;
                    break;
                }
        }

        if (chosen < 0 && _preferredSsid.length()) chosen = indexOf(_preferredSsid);
        if (chosen < 0) chosen = 0;

        if (chosen > 0) {
            StoredNetwork n = _networks[chosen];
            _networks.erase(_networks.begin() + chosen);
            _networks.insert(_networks.begin(), n);
        }
        _preferredSsid = _networks.front().ssid;
        LOGF("[WIFI] Priority network: %s%s\n", _networks.front().ssid.c_str(),
             (_lastGoodSsid.length() && _lastGoodSsid == _networks.front().ssid)
                 ? " (last working)" : "");
    }

    void _logNetworks() {
        for (size_t i = 0; i < _networks.size(); i++)
            LOGF("  [%d] %s (last=%d)\n", (int)i, _networks[i].ssid.c_str(),
                 _networks[i].lastConnected ? 1 : 0);
    }

    void _loadNetworks() {
        _networks.clear();
        _preferredSsid = "";
        _lastGoodSsid = "";

        Preferences prefs;
        if (!prefs.begin("wificfg", true)) {
            LOGF("[WIFI] NVS read failed — starting with no saved networks\n");
            return;
        }
        _preferredSsid = prefs.getString("pref", "");
        _lastGoodSsid = prefs.getString("lastGood", "");
        String blob = prefs.getString("list", "");

        if (blob.length() == 0) {
            // No list yet: migrate the older per-slot layout once, then rewrite it.
            uint8_t count = prefs.getUChar("count", 0);
            if (count > MAX_SAVED_NETWORKS) count = MAX_SAVED_NETWORKS;
            for (uint8_t i = 0; i < count; i++) {
                String s = prefs.getString(("s" + String(i) + "_s").c_str(), "");
                String p = prefs.getString(("s" + String(i) + "_p").c_str(), "");
                bool last = prefs.getBool(("s" + String(i) + "_l").c_str(), false);
                if (s.length() > 0) {
                    StoredNetwork n;
                    n.ssid = s; n.password = p; n.lastConnected = last;
                    _networks.push_back(n);
                }
            }
            prefs.end();
            if (!_networks.empty()) {
                _applyPreferredOrder();
                _persistNetworks();
            }
            LOGF("Loaded %d network(s) (migrated from old layout)\n", (int)_networks.size());
            _logNetworks();
            return;
        }
        prefs.end();

        int start = 0;
        while (start <= (int)blob.length()) {
            int nl = blob.indexOf('\n', start);
            String line = (nl < 0) ? blob.substring(start) : blob.substring(start, nl);
            int tab = line.indexOf('\t');
            if (tab > 0) {
                StoredNetwork n;
                n.ssid = _decodeField(line.substring(0, tab));
                n.password = _decodeField(line.substring(tab + 1));
                if (n.ssid.length()) _networks.push_back(n);
            }
            if (nl < 0) break;
            start = nl + 1;
        }

        _applyPreferredOrder();
        LOGF("Loaded %d network(s)\n", (int)_networks.size());
        _logNetworks();

        // If no entries are free, every later save/delete fails silently — that is how a
        // deleted network used to come back after a reboot. Visible in the System Log tab.
        nvs_stats_t st;
        if (nvs_get_stats("nvs", &st) == ESP_OK)
            LOGF("NVS free entries: %u/%u\n", (unsigned)st.free_entries, (unsigned)st.total_entries);
    }

    bool _saveNetwork(const String& ssid, const String& password) {
        for (int i = (int)_networks.size() - 1; i >= 0; i--)
            if (_networks[i].ssid == ssid) _networks.erase(_networks.begin() + i);

        StoredNetwork n;
        n.ssid = ssid;
        n.password = password;
        n.lastConnected = false;
        _networks.insert(_networks.begin(), n);
        while (_networks.size() > (size_t)MAX_SAVED_NETWORKS) _networks.pop_back();

        // Saving selects this network for the immediate attempt below, but it does NOT
        // become the "last working" network until it actually connects. Automatic retry
        // keeps preferring the last good one until then.
        _preferredSsid = ssid;

        bool ok = _persistNetworks();
        LOGF("[WIFI] '%s' saved%s\n", ssid.c_str(), ok ? "" : " (RAM only — flash write failed)");
        return ok;
    }

    bool _deleteNetwork(const String& ssid) {
        for (size_t i = 0; i < _networks.size(); i++)
            if (_networks[i].ssid == ssid) {
                _networks.erase(_networks.begin() + i);
                break;
            }
        if (_lastGoodSsid == ssid) _lastGoodSsid = "";
        if (_preferredSsid == ssid)
            _preferredSsid = _networks.empty() ? String("") : _networks.front().ssid;

        bool ok = _persistNetworks();
        LOGF("[WIFI] Forgot '%s' — %s\n", ssid.c_str(),
             ok ? "removed and saved" : "removed from RAM only, flash write FAILED");

        // A forgotten network must not keep running the link we built with it.
        if (_connected && WiFi.SSID() == ssid) {
            LOGF("[WIFI] Disconnecting from forgotten network '%s'\n", ssid.c_str());
            WiFi.disconnect(false, false);
            _connected = false;
            _staState = STA_DISCONNECTED;
            _lastFailTime = millis();
        } else if (_staState == STA_CONNECTING && _connectingSsid == ssid) {
            _suppressDisconnectUntil = millis() + 700;
            _connectingSsid = "";
            WiFi.disconnect(false, false);
            _staState = STA_DISCONNECTED;
            _lastFailTime = millis();
        }
        return ok;
    }

    bool _forgetAllNetworks() {
        _networks.clear();
        _preferredSsid = "";
        _lastGoodSsid = "";
        bool ok = _persistNetworks();
        LOGF("[WIFI] All saved networks cleared — %s\n", ok ? "saved" : "flash write FAILED");

        if (_connected || _staState == STA_CONNECTING) {
            _suppressDisconnectUntil = millis() + 700;
            _connectingSsid = "";
            WiFi.disconnect(false, false);
            _connected = false;
            _staState = STA_DISCONNECTED;
            _lastFailTime = millis();
        }
        return ok;
    }

    // ================ Connection ================

    void _markLastConnected(const String& ssid) {
        int idx = -1;
        for (size_t i = 0; i < _networks.size(); i++) {
            _networks[i].lastConnected = (_networks[i].ssid == ssid);
            if (_networks[i].lastConnected) idx = (int)i;
        }

        if (ssid.length() > 0 && idx >= 0) {
            // Keep the saved list in recency order: the network that just worked is first.
            if (idx > 0) {
                StoredNetwork n = _networks[idx];
                _networks.erase(_networks.begin() + idx);
                _networks.insert(_networks.begin(), n);
            }
            _lastGoodSsid = ssid;
            _preferredSsid = ssid;
            LOGF("[WIFI] Last working network set to '%s'\n", ssid.c_str());
        }
        _persistNetworks();
    }

    // ================ HTTP ================

    void _handleClient() {
        // A nested call (the WiFi-scan wait loop calls this) must not re-enter the
        // parser: one stuck request would then nest handlers until the stack died.
        if (_inHttp) return;
        _inHttp = true;
        _handleClientInner();
        _inHttp = false;
    }

    void _handleClientInner() {
        if (!_serverEnabled) return;
        WiFiClient client = _server.available();
        if (!client) return;
        _lastHttpRequestMs = millis();

        // One stuck or half-open peer must never freeze the meter. Browsers open
        // speculative "preconnect" sockets that send nothing at all; the old loop
        // busy-spun on those for a full 2 s (per socket!) inside the single-threaded
        // loop, which is what made the whole device look hung. Short socket timeouts
        // plus an idle deadline bound every connection to a few hundred milliseconds.
        client.setNoDelay(true);
        client.setTimeout(1);   // 1 s cap on any single blocking socket op

        String req;
        req.reserve(768);
        _currentRequest = "";
        _streamed = false;
        _requestPath = "/";
        _postBody = "";

        const unsigned int kMaxRequest  = 4096;   // headers + small form body
        // In client mode the only reachable page is the read-only log view, so a stuck
        // or speculative peer is cut off much sooner. The publish task runs on its own
        // core; this just keeps the main loop responsive for the PZEM/OLED work.
        const bool logsOnly = (_mode == NET_CLIENT);
        const unsigned long kFirstByte  = logsOnly ? 200 : 400;    // preconnect: nothing sent
        const unsigned long kHeaderWait = logsOnly ? 700 : 1500;   // partial request arriving
        unsigned long start = millis();
        bool headersDone = false;

        while (client.connected()) {
            int avail = client.available();
            if (avail > 0) {
                while (avail-- > 0 && req.length() < kMaxRequest) {
                    char c = (char)client.read();
                    req += c;
                    if (c == '\n' && req.endsWith("\r\n\r\n")) { headersDone = true; break; }
                }
                if (headersDone || req.length() >= kMaxRequest) break;
            } else {
                unsigned long waited = millis() - start;
                if (req.length() == 0 && waited > kFirstByte) break;
                if (waited > kHeaderWait) break;
                delay(1);   // yield to WiFi/TCP and the rest of the sketch
            }
        }

        int sp1 = req.indexOf(' ');
        if (sp1 < 0) { client.stop(); return; }
        int sp2 = req.indexOf(' ', sp1 + 1);
        _requestMethod = req.substring(0, sp1);
        if (sp2 > sp1) _requestPath = req.substring(sp1 + 1, sp2);
        // Drop any query string so "/api/logs?ts=…" still hits the log handler.
        int qm = _requestPath.indexOf('?');
        if (qm >= 0) _requestPath = _requestPath.substring(0, qm);

        // ---- CLIENT mode: read-only log endpoint only -------------------------
        // The station link is up and publishing; the setup AP and the settings UI stay
        // off. Exposing exactly one GET-only view here lets an operator watch the
        // [HTTP] Timing / [MAIN] publish lines while the meter keeps working. Every
        // other path (settings, connect, OTA, clear, reset) is refused, so this can
        // never change the meter or restart its radio.
        if (logsOnly) {
            if (_requestMethod == "GET" && _requestPath == "/api/logs") {
                _handleLogs();
            } else if (_requestMethod == "GET" &&
                       (_requestPath == "/" || _requestPath == "/logs" || _requestPath == "/logs/")) {
                const String page = WebDashboard::buildLogsOnlyPage();
                _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: " +
                                  String(page.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + page;
            } else if (_requestMethod == "GET" && _requestPath == "/favicon.ico") {
                _currentRequest = "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n";
            } else {
                const String nf = "client mode: logs only\n";
                _currentRequest = "HTTP/1.1 404 Not Found\r\nContent-Type: text/plain\r\nContent-Length: " +
                                  String(nf.length()) + "\r\nConnection: close\r\n\r\n" + nf;
            }
            if (client.connected()) client.print(_currentRequest);
            client.stop();
            return;
        }

        // A real page request (not the dashboard's /api/live polling) means an operator
        // just opened or refreshed the UI, so the display should wake from standby.
        if (!_requestPath.startsWith("/api/")) _uiActivity = true;

        // Local firmware upload: a 1.4 MB body must stream straight into the OTA
        // partition. It must be handled BEFORE the generic body reader below, which
        // buffers at most 1 KB and would silently truncate the image.
        if (_requestMethod == "POST" && _requestPath == "/api/ota-upload") {
            _handleLocalOtaUpload(client, req);
            return;
        }

        if (_requestMethod == "POST") {
            String lowerReq = req;
            lowerReq.toLowerCase();
            int cli = lowerReq.indexOf("content-length: ");
            if (cli >= 0) {
                int cle = lowerReq.indexOf("\r\n", cli);
                int blen = (cle > cli) ? lowerReq.substring(cli + 16, cle).toInt() : 0;
                if (blen > 0 && blen <= 1024) {
                    int bstart = req.indexOf("\r\n\r\n");
                    if (bstart >= 0) {
                        bstart += 4;
                        unsigned long bodyDeadline = millis() + 800;
                        while ((int)req.length() < bstart + blen && client.connected() &&
                               millis() < bodyDeadline) {
                            if (client.available()) req += (char)client.read();
                            else delay(1);
                        }
                        if (bstart + blen <= (int)req.length())
                            _postBody = req.substring(bstart, bstart + blen);
                    }
                }
            }
        }

        if (_requestPath == "/api/connect")  _handleConnect();
        else if (_requestPath == "/api/forget")  _handleForget();
        else if (_requestPath == "/api/forget-all") _handleForgetAll();
        else if (_requestPath == "/api/info")   _handleInfo();
        else if (_requestPath == "/api/live")   _handleLive();
        else if (_requestPath == "/api/raw")    _handleRaw();
        else if (_requestPath == "/api/config") _handleConfig();
        else if (_requestPath == "/api/alarms") _handleAlarms();
        else if (_requestPath == "/api/alarms/clear") _handleAlarmsClear();
        else if (_requestPath == "/api/outage")     _handleOutageStatus();
        else if (_requestPath == "/api/energy")    _handleEnergy();

        else if (_requestPath == "/api/reset")     _handleReset();
        else if (_requestPath == "/api/ota-check") _handleOtaCheck();
        else if (_requestPath == "/api/ota-status") _handleOtaStatus();
        else if (_requestPath == "/api/logs")      _handleLogs();
        else if (_requestPath == "/api/scan")      _handleWifiScan();
        else if (_requestPath == "/style.css")  _handleCss();
        else if (_requestPath == "/favicon.ico") { _currentRequest = "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"; }
        else                                    _handleRoot(client);

        // The dashboard streams its own chunked response; every other handler fills
        // _currentRequest and is written here. Never write to a peer that already left:
        // NetworkClient::write() retries for up to 10 s on a dead socket, which is
        // indistinguishable from a hang.
        if (!_streamed && client.connected()) {
            client.print(_currentRequest);
        }
        client.stop();

        // /api/connect asked for client mode. The reply above has to leave the radio
        // before the AP is switched off, otherwise the phone sees a dead connection
        // instead of "Saved" — hence the short delay and the deferred switch.
        if (_pendingModeSwitch) {
            _pendingModeSwitch = false;
            delay(200);
            enterClientMode();
        }
    }

    void _handleLogs() {
        if (_requestMethod == "POST") {
            logManager.clear();
            String json = "{\"ok\":true}";
            _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                              String(json.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + json;
        } else {
            String json = logManager.getJson();
            _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                              String(json.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + json;
        }
    }

    void _handleInfo() {
        const bool serverMode = (_mode == NET_SERVER);
        String apIP = serverMode ? WiFi.softAPIP().toString() : String("0.0.0.0");
        String staIP = _connected ? WiFi.localIP().toString() : "---";
        String staSSID = _connected ? WiFi.SSID() : (_connectingSsid.length() ? _connectingSsid : "---");
        String staStatus = serverMode ? "off"
                          : (_connected ? "connected"
                          : (_staState == STA_CONNECTING ? "connecting" : "disconnected"));
        String json = "{\"ap\":\"" + AP_SSID + "\",\"apIP\":\"" + apIP + "\""
                      ",\"sta\":\"" + staSSID + "\",\"ip\":\"" + staIP + "\""
                      ",\"staStatus\":\"" + staStatus + "\""
                       ",\"reason\":" + String(_lastDisconnectReason) + 
                       ",\"mqtt\":false,\"saved\":[";
        for (size_t i = 0; i < _networks.size(); i++) {
            if (i > 0) json += ",";
            json += "{\"ssid\":\"" + _escapeJson(_networks[i].ssid) + "\""
                    ",\"last\":" + String(_connected && _networks[i].ssid == WiFi.SSID() ? "true" : "false") + "}";
        }
        json += "]";   // close "saved" (the object itself is closed after the diagnostics)

        // Reset diagnostics (see global.h / energy_monitor.ino). "rst" is the reason the
        // CURRENT run started; "lastUp" is how long the PREVIOUS run survived.
        // "wst" = Arduino wl_status_t, "assoc" = associated but no IP yet.
        json += ",\"boot\":" + String(g_diagBootCount) +
                ",\"rst\":" + String(g_diagResetReason) +
                ",\"wst\":" + String((int)WiFi.status()) +
                ",\"assoc\":" + String(_associated ? "true" : "false") +
                ",\"rstName\":\"" + String(resetReasonName(g_diagResetReason)) + "\"" +
                ",\"up\":" + String(millis() / 1000) +
                ",\"lastUp\":" + String(g_diagLastUptimeS) +
                ",\"heap\":" + String((uint32_t)ESP.getFreeHeap()) +
                ",\"minHeap\":" + String(g_diagMinHeap) +
                ",\"maxBlock\":" + String((uint32_t)ESP.getMaxAllocHeap()) +
                // Last publish outcome: 0 = not tried yet, <0 = transport error.
                ",\"srv\":" + String(configManager.getServerStatus()) +
                ",\"srvErr\":\"" + _escapeJson(configManager.getServerStatusErr()) + "\"" +
                // Link quality + exact build: the two things needed to tell "the server
                // rejected us" apart from "the Wi-Fi is marginal" without a serial console.
                ",\"rssi\":" + String(serverMode ? 0 : WiFi.RSSI()) +
                ",\"hw\":\"" HW_TAG "\",\"build\":\"" BUILD_TAG "\"" +
                ",\"mode\":\"" + (serverMode ? "server" : "client") + "\"" +
                ",\"apOn\":" + String(_apOn ? "true" : "false") +
                ",\"srvOn\":" + String(_serverEnabled ? "true" : "false") + "}";

        _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                          String(json.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + json;
    }

    void _handleLive() {
        String json;
        if (_liveDataRef) {
            // The alarm set lives on the .NET server; this page only shows the mirrored
            // counts, which are appended below with the other live fields.
            json = WebDashboard::dataToJson(*_liveDataRef, configManager.isServerReachable(), "", configManager.getPhaseCount());
            // Append time-valid, temp threshold and the last publish outcome. The last
            // two let the page say WHY the server is unreachable ("connect failed",
            // "HTTP 401", …) instead of just painting the banner red.
            String tv = energyTracker.hasValidTime() ? "true" : "false";
            int pos = json.lastIndexOf('}');
            if (pos > 0) {
                json = json.substring(0, pos) +
                       ",\"tv\":" + tv +
                       ",\"tt\":" + String(configManager.getTemperatureThreshold(), 1) +
                       ",\"sc\":" + String(configManager.getServerStatus()) +
                       ",\"se\":\"" + _escapeJson(configManager.getServerStatusErr()) + "\"" +
                       ",\"pa\":" + String(configManager.isPendingApproval() ? "true" : "false") +
                       ",\"alarmTotal\":" + String(configManager.getServerAlarmTotal()) +
                       ",\"alarmCritical\":" + String(configManager.getServerAlarmCritical()) +
                       ",\"alarmWarning\":" + String(configManager.getServerAlarmWarning()) +
                       "}";
            }
        } else {
            json = "{\"t\":\"\",\"d\":\"\",\"f\":0,\"a\":[0,0,0,0,0,0],\"b\":[0,0,0,0,0,0],\"c\":[0,0,0,0,0,0],\"pt\":0,\"sr\":false,\"tv\":false}";
        }
        _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                          String(json.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + json;
    }

    // Uncalibrated registers, straight from each PZEM module. Nothing here is
    // scaled, smoothed or recomputed: this is the diagnostic view that shows
    // what the meters actually measure. `pf` is the module's own register and is
    // the ONLY PF used by telemetry, alarms and billing; `cpf` is P/(V·I) computed
    // from the same raw numbers purely for comparison in this panel, and `age` is
    // how long ago that phase was read (ms, -1 = never).
    void _handleRaw() {
        PhaseData a = combiner.getPhaseA().getLast();
        PhaseData b = combiner.getPhaseB().getLast();
        PhaseData c = combiner.getPhaseC().getLast();
        uint32_t now = millis();

        String j = "{";
        j += "\"t\":\"" + getTimestamp() + "\"";
        j += ",\"d\":\"" + _escapeJson(combiner.getCache().deviceId) + "\"";
        j += ",\"f\":" + WebDashboard::_num(combiner.getPhaseA().getLastFreq(), 2);
        j += ",\"pc\":" + String(configManager.getPhaseCount());
        j += ",\"en\":" + String(g_calEnabled ? "true" : "false");
        j += ",\"calRev\":" + String(g_calRev);
        j += ",\"cal\":{";
        for (int p = 0; p < 3; p++) {
            if (p > 0) j += ",";
            j += "\"";
            j += (char)('a' + p);
            j += "\":{\"v\":" + WebDashboard::_num(g_cal[p].voltage, 4) +
                 ",\"i\":" + WebDashboard::_num(g_cal[p].current, 4) +
                 ",\"p\":" + WebDashboard::_num(g_cal[p].power, 4) +
                 ",\"pf\":" + WebDashboard::_num(g_cal[p].pf, 4) +
                 ",\"e\":" + WebDashboard::_num(g_cal[p].energy, 4) +
                 ",\"off\":" + WebDashboard::_num(g_cal[p].offset, 4) + "}";
        }
        j += "}";

        auto addPhase = [&](const String& name, const PhaseData& p) {
            float s = p.voltage * p.current;
            float cpf = s > 0.001f ? constrain(p.power / s, 0.0f, 1.0f) : 0.0f;
            float q = sqrt(max(0.0f, s * s - p.power * p.power));
            long age = p.lastMs ? (long)(now - p.lastMs) : -1;
            j += ",\"" + name + "\":{";
            j += "\"v\":" + WebDashboard::_num(p.voltage, 2);
            j += ",\"i\":" + WebDashboard::_num(p.current, 3);
            j += ",\"p\":" + WebDashboard::_num(p.power, 2);
            j += ",\"pf\":" + WebDashboard::_num(p.pf, 2);
            j += ",\"e\":" + WebDashboard::_num(p.energy, 3);
            j += ",\"s\":" + WebDashboard::_num(s, 2);
            j += ",\"cpf\":" + WebDashboard::_num(cpf, 3);
            j += ",\"q\":" + WebDashboard::_num(q, 2);
            j += ",\"age\":" + String(age);
            j += ",\"ok\":" + String(p.connected ? 1 : 0);
            j += "}";
        };
        addPhase("a", a);
        addPhase("b", b);
        addPhase("c", c);
        j += "}";

        _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                          String(j.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + j;
    }

    void _handleConfig() {
        // The device page is read-only: every threshold, interval, calibration factor and
        // the NTC offset come from the server. A POST is accepted for backward
        // compatibility with a cached page but deliberately changes nothing; GET always
        // returns the values currently in effect.
        String json = configManager.toJson();
        _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                          String(json.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + json;
    }

    void _handleAlarms() {
        // Mirror of the server's decision, not a local list. The meter has no alarm
        // engine of its own, so this is exactly what the .NET server last reported.
        String json = "{\"total\":" + String(configManager.getServerAlarmTotal()) +
                      ",\"critical\":" + String(configManager.getServerAlarmCritical()) +
                      ",\"warning\":" + String(configManager.getServerAlarmWarning()) +
                      ",\"synced\":" + String(configManager.getServerAlarmSyncMs() > 0 ? "true" : "false") +
                      "}";
        _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                          String(json.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + json;
    }

    void _handleAlarmsClear() {
        // The .NET server owns the alarm set. A clear pressed here only queues a request:
        // the server resolves its open alarms, bumps the clear epoch, and the next publish
        // response carries the empty state. The mirror is zeroed now so the LED reacts
        // immediately; if the fault is still active the server re-raises it and the next
        // response paints it red again.
        configManager.resetServerAlarmState();
        configManager.requestAlarmClear();
        String json = "{\"ok\":true}";
        _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                          String(json.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + json;
    }

    void _handleOutageStatus() {
        String json = outageBuffer.getStatusJson();
        _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                          String(json.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + json;
    }

    void _handleEnergy() {
        String json = energyTracker.toJson();
        _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                          String(json.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + json;
    }

    void _handleReset() {
        // Energy counters are intentionally NOT reset here. A device-only reset
        // zeroed the local day/month/year while the server kept its own totals,
        // which is exactly how the two views diverged (63 Wh vs 367 Wh). The only
        // energy reset is the server's /reset-data: it clears the server history
        // and asks the device to reset, so both sides always move together.
        // Alarms are server-owned: clear the mirrored state and queue the request that
        // makes the server resolve its own open set. The outage buffer is local data and
        // is cleared here.
        configManager.resetServerAlarmState();
        outageBuffer.clear();
        // Same rule as /api/alarms/clear: a local clear is mirrored to the server.
        configManager.requestAlarmClear();
        String json = "{\"ok\":true,\"msg\":\"Alarms and outage cleared\"}";
        _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                          String(json.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + json;
    }

    void _handleRoot(WiFiClient& client) {
        // Streamed, chunked: the page is far bigger than the free heap allows to buffer
        // (see ChunkedSink). Headers first, then the sections one at a time.
        client.setNoDelay(true);
        client.setTimeout(1);
        LOGF("[WEB] GET / - free heap %u, largest block %u\n",
             ESP.getFreeHeap(), ESP.getMaxAllocHeap());
        client.print(F("HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\n"
                       "Cache-Control: no-cache\r\nTransfer-Encoding: chunked\r\n"
                       "Connection: close\r\n\r\n"));

        ChunkedSink out(client);
        _buildHtmlPage(out);
        if (out.failed()) {
            // The tab was closed/navigated away mid-transfer. Stop immediately: every
            // further chunk would block up to 10 s waiting for a peer that is gone.
            LOGF("[WEB] GET / - peer left mid-page, aborted (heap %u)\n", ESP.getFreeHeap());
            _streamed = true;
            return;
        }
        out.finish();

        _streamed = true;
        LOGF("[WEB] GET / - sent, free heap %u\n", ESP.getFreeHeap());
    }

    void _handleWifiScan() {
        // Only reachable in server mode: the page is off in client mode, and in server
        // mode the station interface is deliberately unassociated, so nothing has to be
        // paused or resumed around the scan. (WiFiScanClass enables the STA interface by
        // itself — that is also why server mode keeps it enabled: toggling it would
        // restart the radio in the middle of the scan and drop the AP.)
        int n = WiFi.scanNetworks(true);
        if (n == WIFI_SCAN_FAILED) {
            delay(200);
            n = WiFi.scanNetworks(true);
        }

        if (n == WIFI_SCAN_RUNNING) {
            unsigned long start = millis();
            while (WiFi.scanComplete() < 0 && millis() - start < 5000) {
                _handleClient();
                delay(10);
            }
            n = WiFi.scanComplete();
        }

        String json = "[";
        if (n > 0) {
            for (int i = 0; i < n; i++) {
                if (i > 0) json += ",";
                String s = WiFi.SSID(i);
                s.replace("\\", "\\\\"); s.replace("\"", "\\\"");
                json += "{\"s\":\"" + s + "\",\"r\":" + String(WiFi.RSSI(i));
                json += ",\"e\":" + String(WiFi.encryptionType(i)) + "}";
            }
        }
        json += "]";
        WiFi.scanDelete();

        _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                          String(json.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + json;
    }

    void _handleCss() {
        String c;
        c += "*{margin:0;padding:0;box-sizing:border-box}";
        c += "body{font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,sans-serif;background:#f2f2f7;color:#1c1c1e;min-height:100vh}";
        c += ".cnt{max-width:480px;margin:0 auto;padding:12px}";
        c += "@media(min-width:768px){.cnt{max-width:1200px}.mon-grid{grid-template-columns:repeat(3,1fr)!important}}";

        c += ".top{background:linear-gradient(135deg,#007aff,#5856d6);margin:-12px -12px 12px;padding:28px 12px 20px;border-radius:0 0 24px 24px;text-align:center;color:#fff}";
        c += ".top h1{font-size:22px;font-weight:700;color:#fff;padding:0}";
        c += ".top h1 span{display:block;font-size:13px;font-weight:400;color:rgba(255,255,255,.7);margin-top:4px}";
        c += ".top .ico{width:48px;height:48px;border-radius:14px;background:rgba(255,255,255,.2);display:inline-flex;align-items:center;justify-content:center;margin-bottom:10px;font-size:22px;backdrop-filter:blur(4px)}";
        c += ".top h1{font-size:16px;font-weight:700;word-break:keep-all;white-space:normal;line-height:1.4}";

        c += ".crd{background:#fff;border-radius:14px;margin-bottom:12px;padding:16px;box-shadow:0 1px 3px rgba(0,0,0,.08)}";
        c += ".crd-hd{font-size:12px;font-weight:600;color:#8e8e93;margin-bottom:12px;letter-spacing:.3px;padding-left:10px;border-left:3px solid #007aff}";

        c += ".rw{display:flex;justify-content:space-between;align-items:center;padding:9px 0}";
        c += ".rw+.rw{border-top:1px solid #f2f2f7}";
        c += ".rw-l{font-size:14px;color:#8e8e93}";
        c += ".rw-r{font-size:14px;font-weight:500;color:#1c1c1e;display:flex;align-items:center;gap:6px}";

        c += ".tag{font-size:11px;font-weight:600;padding:2px 10px;border-radius:20px}";
        c += ".tag-gr{background:#e8f5e9;color:#2e7d32}";
        c += ".tag-rd{background:#ffebee;color:#c62828}";
        c += ".tag-gy{background:#f2f2f7;color:#8e8e93}";
        c += ".tag-bl{background:#e3f2fd;color:#1565c0}";

        c += ".lst{list-style:none}";
        c += ".btn-p{background:#007aff;color:#fff;border:none;padding:10px 22px;border-radius:10px;font-size:14px;font-weight:600;cursor:pointer}";
        c += ".btn-p:hover{background:#0062cc}";
        c += ".btn-p:disabled{background:#a0c4ff;cursor:default}";
        c += ".btn-s{border:1px solid #e0e0e0;background:#fff;color:#1c1c1e;padding:10px 22px;border-radius:10px;font-size:14px;font-weight:500;cursor:pointer}";
        c += ".fld{margin-bottom:12px}";
        c += ".fld label{display:block;font-size:12px;color:#8e8e93;margin-bottom:4px;font-weight:500}";
        c += ".fld input{width:100%;padding:10px 12px;border:1px solid #e0e0e0;border-radius:10px;font-size:14px;outline:none;transition:border-color .2s}";
        c += ".fld input:focus{border-color:#007aff}";
        c += ".fld-rw{display:flex;gap:8px}";
        c += ".fld-rw .fld{flex:1}";
        c += ".btns{display:flex;gap:8px;margin-top:12px}";
        c += ".btns .btn-p{flex:1}";
        c += ".toast{padding:8px 12px;border-radius:8px;font-size:12px;margin-top:8px;text-align:center}";
        c += ".toast.ok{background:#e8f5e9;color:#2e7d32}";
        c += ".toast.er{background:#ffebee;color:#c62828}";
        c += ".toast.wa{background:#fff8e1;color:#f57f17}";
        c += ".fw-li{display:flex;align-items:center;padding:12px 0;gap:10px}";
        c += ".fw-li+.fw-li{border-top:1px solid #f2f2f7}";
        c += ".fw-li .fw-nm{flex:1;font-size:14px;font-weight:500}";
        c += ".fw-li .fw-bd{font-size:11px;padding:2px 8px;border-radius:4px;background:#e8f5e9;color:#2e7d32;font-weight:600}";
c += ".fw-li .fw-dl{font-size:12px;color:#ff3b30;background:none;border:1px solid #ffcdd2;cursor:pointer;padding:4px 10px;border-radius:6px;font-weight:500}";
c += ".fw-li .fw-dl:hover{background:#ffebee;border-color:#ff3b30}";
        c += ".crd-hd .fw-dl{font-size:11px;font-weight:600;color:#ff3b30;background:none;border:1px solid #ffcdd2;cursor:pointer;padding:3px 9px;border-radius:6px}";
        c += ".crd-hd .fw-dl:hover{background:#ffebee;border-color:#ff3b30}";
        c += ".fw-empty{padding:20px;text-align:center;color:#8e8e93;font-size:13px}";
        c += ".net-item{padding:10px;margin:4px 0;border:1px solid #e0e0e0;border-radius:10px;cursor:pointer;background:#fff;transition:.15s}";
        c += ".net-item:hover{border-color:#007aff;background:#f0f7ff}";

        // Log panel. The box now grows to the bottom of the page instead of being a fixed
        // 400 px window showing six lines: a request, its HTTP status and its body are the
        // minimum an operator needs to diagnose a publish. 100dvh (with a 100vh fallback)
        // keeps the height inside the visible area on phones, where the browser toolbar is
        // not part of 100vh.
        //
        // flex + justify-content:flex-end pins the newest line to the bottom edge when the
        // trimmed list is a few pixels shorter than the box (a whole row cannot be split),
        // so the leftover space stays at the top like a terminal instead of a dead strip
        // under the last line. #logList must not shrink, or a too-tall list would be
        // clamped and the trim loop would think it already fits.
        c += ".log-container{display:flex;flex-direction:column;justify-content:flex-end;background:#0d1117;border-radius:10px;padding:8px;height:clamp(260px,calc(100vh - 340px),680px);height:clamp(260px,calc(100dvh - 340px),680px);overflow-y:auto;overscroll-behavior:contain;-webkit-overflow-scrolling:touch;font-family:&apos;SF Mono&apos;,&apos;Cascadia Code&apos;,&apos;Courier New&apos;,monospace;font-size:11px;line-height:1.5;direction:ltr;text-align:left}";
        c += "#logList{flex:0 0 auto}";
        c += ".log-entry{display:flex;gap:8px;padding:2px 4px;border-bottom:1px solid #1e1e2e;word-break:break-word;overflow-wrap:anywhere}";
        c += ".log-entry:last-child{border-bottom:none}";
        c += ".log-ts{color:#6e7681;white-space:nowrap;flex-shrink:0;min-width:52px}";
        c += ".log-msg{color:#c9d1d9;flex:1;min-width:0}";
        c += ".log-err .log-msg{color:#f85149}";
        c += ".log-ok .log-msg{color:#3fb950}";
        c += ".log-warn .log-msg{color:#d29922}";
        c += ".log-empty{margin:auto;text-align:center;padding:24px 16px;color:#6e7681;font-size:13px}";
        c += ".log-error{text-align:center;padding:16px;color:#f85149;font-size:12px}";
        c += ".log-hdr{gap:8px;flex-wrap:nowrap}";
        c += ".log-hdr h2{white-space:nowrap}";
        c += ".log-tools{display:flex;align-items:center;gap:10px;flex-shrink:0}";
        c += ".log-auto-lbl{font-size:12px;font-weight:600;color:#8e8e93}";
        c += ".log-tools .tgl{width:42px;height:24px}";
        c += ".log-tools .tgl .sl{border-radius:12px}";
        c += ".log-tools .tgl .sl::before{width:18px;height:18px;left:3px;bottom:3px}";
        c += ".log-tools .tgl input:checked+.sl::before{transform:translateX(18px)}";
        c += ".log-clear{background:transparent;border:1px solid #e0e0e0;border-radius:8px;padding:6px 14px;font-size:12px;font-weight:600;cursor:pointer;color:#555;transition:all .2s;white-space:nowrap}";
        c += ".log-clear:hover{background:#ffebee;border-color:#ff3b30;color:#ff3b30}";
        c += "@media(max-width:420px){.log-container{height:clamp(240px,calc(100vh - 300px),70vh);height:clamp(240px,calc(100dvh - 300px),70vh);font-size:10.5px}.log-auto-lbl{display:none}.log-hdr h2{font-size:16px}.log-clear{padding:6px 10px}}";

        c += ".sp{text-align:center;padding:40px 0;color:#8e8e93}";
        c += ".sp::after{content:'';display:inline-block;width:22px;height:22px;border:3px solid #e0e0e0;border-top-color:#007aff;border-radius:50%;animation:sp .7s linear infinite}";
        c += "@keyframes sp{to{transform:rotate(360deg)}}";

        c += WebDashboard::buildStyles();
        _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: text/css; charset=utf-8\r\nContent-Length: " +
                          String(c.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + c;
    }

    void _handleOtaCheck() {
        if (otaUpdater.isUpdateInProgress()) {
            String json = "{\"ok\":false,\"msg\":\"Update already in progress\"}";
            _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                              String(json.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + json;
            return;
        }
        if (!_connected) {
            // Server mode: the station link is off, so there is no route to the update
            // server. Say so instead of pretending a check was triggered.
            String json = "{\"ok\":false,\"msg\":\"No station link in server mode - updates are checked while publishing\"}";
            _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                              String(json.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + json;
            return;
        }
        otaUpdater.triggerCheck();
        String json = "{\"ok\":true,\"msg\":\"Check triggered\"}";
        _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                          String(json.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + json;
    }

    void _handleOtaStatus() {
        String json;
        if (otaUpdater.isUpdateInProgress()) {
            json = "{\"status\":\"updating\",\"version\":\"" + otaUpdater.getNewVersion() + "\"}";
        } else {
            json = "{\"status\":\"idle\",\"version\":\"" CURRENT_VERSION "\",\"hw\":\"" HW_TAG "\"}";
        }
        _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                          String(json.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + json;
    }

    // ── Local firmware upload (device page, no internet) ─────────────────────
    //
    // The browser posts the raw .bin body (no multipart, no form field): the file name
    // is irrelevant here too, exactly like on the server. The body is streamed straight
    // into the inactive OTA slot, so a 1.4 MB image never has to fit in RAM. The image
    // is committed only if it carries this board's HW_TAG (checked in ota_updater.h),
    // so a classic-board image uploaded by mistake is rejected instead of booting with
    // the wrong pin map.
    void _handleLocalOtaUpload(WiFiClient& client, const String& headers) {
        LOGD("[OTA] Local upload: request received from the device page");

        // Every path answers AND logs. A silent failure here is the worst outcome for the
        // operator: the button appears to do nothing and there is nothing to diagnose.
        auto send = [&](int code, const String& json) {
            _sendJson(client, code, json);
            client.flush();
            delay(60);          // let the last segment leave before the socket is closed
            client.stop();
        };
        auto fail = [&](const String& msg) {
            LOGF("[OTA] Local upload refused: %s\n", msg.c_str());
            send(400, "{\"ok\":false,\"msg\":\"" + _escapeJson(msg) + "\"}");
        };

        if (otaUpdater.isUpdateInProgress()) {
            fail("An update is already in progress; wait for it to finish");
            return;
        }

        String lower = headers;
        lower.toLowerCase();
        if (lower.indexOf("transfer-encoding: chunked") >= 0) {
            fail("Chunked upload is not supported - use a normal file upload");
            return;
        }

        // Content-Length is the only size source: the partition is opened with an exact
        // size, so an unknown length is refused instead of guessed.
        long total = -1;
        int cl = lower.indexOf("content-length:");
        if (cl >= 0) {
            int p = cl + 15;
            while (p < (int)lower.length() && (lower[p] == ' ' || lower[p] == '\t')) p++;
            long v = 0;
            bool any = false;
            while (p < (int)lower.length() && lower[p] >= '0' && lower[p] <= '9') {
                v = v * 10 + (lower[p] - '0');
                any = true;
                p++;
                if (v > 4L * 1024L * 1024L) break;
            }
            if (any) total = v;
        }
        if (total < 0) { fail("Missing or invalid Content-Length"); return; }

        // Readiness probe: the page posts an empty body on load, so the operator learns
        // right away whether this build can take a local upload - instead of clicking a
        // button that may belong to an older page.
        if (total == 0) {
            LOGD("[OTA] Local upload: readiness probe");
            send(200, "{\"ok\":true,\"ready\":true,\"build\":\"" BUILD_TAG "\",\"hw\":\"" HW_TAG "\",\"max\":" +
                      String((unsigned long)OTA_LOCAL_MAX_BYTES) +
                      ",\"free\":" + String((uint32_t)ESP.getFreeHeap()) + "}");
            return;
        }
        if (total > (long)OTA_LOCAL_MAX_BYTES) {
            fail("File is larger than the OTA partition (" + String((unsigned long)(OTA_LOCAL_MAX_BYTES / 1024)) + " KB)");
            return;
        }

        String err;
        if (!otaUpdater.beginLocalUpdate((size_t)total, err)) { fail(err); return; }
        LOGF("[OTA] Local upload started: %ld bytes, free heap %u\n", total, (unsigned)ESP.getFreeHeap());

        uint8_t buf[1024];
        size_t got = 0;
        size_t lastMark = 0;
        unsigned long lastData = millis();
        unsigned long lastDisp = 0;
        bool ok = true;

        while (got < (size_t)total) {
            int avail = client.available();
            if (avail <= 0) {
                // 60 s of silence means the browser really gave up (a phone switching
                // between cells, or a closed tab), not a slow flash erase.
                if (!client.connected() || millis() - lastData > 60000UL) { ok = false; break; }
                delay(2);
                continue;
            }
            size_t want = (size_t)avail < sizeof(buf) ? (size_t)avail : sizeof(buf);
            if (want > (size_t)total - got) want = (size_t)total - got;
            int n = client.read(buf, want);
            if (n <= 0) {
                if (!client.connected() || millis() - lastData > 60000UL) { ok = false; break; }
                delay(2);
                continue;
            }
            lastData = millis();
            if (!otaUpdater.writeLocal(buf, (size_t)n)) { ok = false; break; }
            got += (size_t)n;

            // A quarter-by-quarter trace in the System Log tab: the operator can prove the
            // upload is moving even when the browser progress bar is unreliable.
            if (got - lastMark >= (size_t)total / 4) {
                lastMark = got;
                LOGF("[OTA] Local upload: %u%% (%u of %u bytes)\n",
                     (unsigned)((got * 100) / (size_t)total), (unsigned)got, (unsigned)total);
            }
            if (millis() - lastDisp > 250) {
                lastDisp = millis();
                oledDisplay.showOtaProgress((int)((got * 100) / (size_t)total), "Uploading...");
            }
        }

        if (!ok || got != (size_t)total) {
            otaUpdater.abortLocalUpdate();
            fail("Upload interrupted at " + String((unsigned long)got) + " of " + String(total) +
                 " bytes - keep the phone close to the board and try again");
            return;
        }

        if (!otaUpdater.endLocalUpdate(err)) { fail(err); return; }

        LOGD("[OTA] Local upload complete: image verified and committed");
        send(200, "{\"ok\":true,\"msg\":\"Firmware written. The board restarts now.\"}");
        oledDisplay.showOtaDone();
        delay(1200);
        ESP.restart();
    }

    void _sendJson(WiFiClient& client, int code, const String& json) {
        const char* reason = code == 200 ? "OK" : (code == 400 ? "Bad Request" : "Error");
        client.print(String("HTTP/1.1 ") + code + " " + reason +
                     "\r\nContent-Type: application/json\r\nContent-Length: " +
                     String(json.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" +
                     json);
    }

    void _handleForget() {
        String ssid;
        int s = _postBody.indexOf("\"ssid\"");
        if (s >= 0) {
            int colon = _postBody.indexOf(':', s + 6);
            int start = _postBody.indexOf('"', colon + 1);
            int end = _postBody.indexOf('"', start + 1);
            if (start >= 0 && end > start) ssid = _postBody.substring(start + 1, end);
        }
        bool ok = false;
        if (ssid.length() > 0) ok = _deleteNetwork(ssid);
        // The portal shows this instead of pretending the network is gone for good.
        String resp = ok ? String("{\"ok\":true}")
                         : String("{\"ok\":false,\"msg\":\"Could not write to flash (NVS full)\"}");
        _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                          String(resp.length()) + "\r\nConnection: close\r\n\r\n" + resp;
    }

    void _handleForgetAll() {
        bool ok = _forgetAllNetworks();
        String resp = ok ? String("{\"ok\":true}")
                         : String("{\"ok\":false,\"msg\":\"Could not write to flash (NVS full)\"}");
        _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                          String(resp.length()) + "\r\nConnection: close\r\n\r\n" + resp;
    }

    void _handleConnect() {
        String ssid, password;
        int s = _postBody.indexOf("\"ssid\"");
        if (s >= 0) {
            int colon = _postBody.indexOf(':', s + 6);
            int start = _postBody.indexOf('"', colon + 1);
            int end = _postBody.indexOf('"', start + 1);
            if (start >= 0 && end > start) ssid = _postBody.substring(start + 1, end);
        }
        int p = _postBody.indexOf("\"password\"");
        if (p >= 0) {
            int colon = _postBody.indexOf(':', p + 9);
            int start = _postBody.indexOf('"', colon + 1);
            int end = _postBody.indexOf('"', start + 1);
            if (start >= 0 && end > start) password = _postBody.substring(start + 1, end);
        }

        if (ssid.length() == 0) {
            LOGF("POST /api/connect — body=[%s]\n", _postBody.c_str());
            _currentRequest = "HTTP/1.1 400 Bad Request\r\nContent-Type: application/json\r\nContent-Length: 22\r\nConnection: close\r\n\r\n{\"ok\":false,\"msg\":\"SSID required\"}";
            return;
        }

        LOGF("POST /api/connect — ssid=[%s]\n", ssid.c_str());

        // Save first so the credentials survive a reboot and this network is the
        // operator's current choice. Clearing the "last working" hint makes the next
        // attempt go to THIS network: an explicit operator choice outranks the network
        // that happened to work before (which stays in the list as the first fallback).
        _lastGoodSsid = "";
        bool saved = _saveNetwork(ssid, password);
        _connectRetryCount = 0;
        _failsSinceReset = 0;
        _operatorConnectSsid = ssid;   // report the outcome on the OLED

        // Saving ends the server session: the answer goes back over the AP, then the
        // board switches to client mode and the AP disappears. The switch is deferred
        // until the reply has left the radio (see the end of _handleClientInner) —
        // switching here would kill the TCP connection mid-response.
        _serverRequested = false;
        _pendingModeSwitch = true;

        String resp = "{\"ok\":true,\"saved\":" + String(saved ? "true" : "false") +
                      ",\"ssid\":\"" + _escapeJson(ssid) +
                      "\",\"msg\":\"Saved. Client mode starts now; this AP will switch off.\"}";
        _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                          String(resp.length()) + "\r\nConnection: close\r\n\r\n" + resp;
    }

    String _escapeJson(const String& s) {
        String out;
        for (size_t i = 0; i < s.length(); i++) {
            char c = s[i];
            if (c == '"' || c == '\\') out += '\\';
            out += c;
        }
        return out;
    }

    void _buildHtmlPage(ChunkedSink& h) {
        h += "<!DOCTYPE html><html><head>";
        h += "<meta charset=utf-8>";
        h += "<meta name=viewport content='width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no'>";
        h += "<title>Energy Monitoring System — ";
        h += g_deviceId.length() ? g_deviceId : String(DEVICE_ID);
        h += "</title>";
        h += "<link rel=stylesheet href=/style.css>";
        h += "</head><body><div class=cnt>";

        h += "<div class=top><div class=ico><svg width=24 height=24 viewBox='0 0 24 24' fill=none stroke=white stroke-width=2 stroke-linecap=round stroke-linejoin=round><circle cx='12' cy='12' r='10'/><polyline points='12 6 12 12 16 14'/></svg></div><h1>Energy Monitoring System</h1><div id=devIdBadge style='display:inline-block;margin-top:4px;padding:2px 10px;border-radius:20px;background:rgba(255,255,255,.18);font-size:13px;font-weight:700;letter-spacing:.5px'>";
        h += (g_deviceId.length() ? g_deviceId : String(DEVICE_ID));
        h += "</div><div id=liveClock style='font-size:14px;font-weight:600;margin-top:6px;opacity:.9'>--:--:--</div></div>";

        // Tabs
        h += "<div class=tab-bar><button class='tab act' id=t0 onclick=swTab(0)>📡 WiFi</button><button class=tab id=t1 onclick=swTab(1)>⚡ Monitor</button><button class=tab id=t2 onclick=swTab(2)>⚙ Settings</button><button class=tab id=t3 onclick=swTab(3)>&#x1F4C4; Log</button></div>";

        // === Panel 0: WiFi Setup ===
        h += "<div class='pan act' id=pan0>";

        // Card: Device Status
        h += "<div class=crd>";
        h += "<div class=crd-hd>Device Status</div>";
        h += "<div class=rw><div class=rw-l>AP Network</div><div class=rw-r id=apN></div></div>";
        h += "<div class=rw><div class=rw-l>AP IP</div><div class=rw-r>192.168.4.1</div></div>";
        h += "<div class=rw><div class=rw-l>Status</div><div class=rw-r id=staS></div></div>";
        h += "<div class=rw><div class=rw-l>Connected To</div><div class=rw-r id=staN>---</div></div>";
        h += "<div class=rw><div class=rw-l>STA IP</div><div class=rw-r id=staI>---</div></div>";
        h += "<div class=rw><div class=rw-l>Last Error</div><div class=rw-r id=staE>---</div></div>";
        h += "</div>";

        // Card: Add Network
        h += "<div class=crd>";
        h += "<div class=crd-hd>Add WiFi Network</div>";
        h += "<div style='margin-bottom:10px'>";
        h += "<button class='btn btn-p' onclick='scanWiFi()' id='scanBtn' type=button>📶 Scan Networks</button>";
        h += "<div id=scanResult style='margin-top:8px'></div>";
        h += "<div id=scanList style='margin-top:4px'></div>";
        h += "</div>";
        h += "<form onsubmit='return doSave(event)'>";
        h += "<div class=fld-rw>";
        h += "<div class=fld><label for=ssidIn>Network Name (SSID)</label><input type=text id=ssidIn placeholder='Enter SSID' autocomplete=off maxlength=32></div>";
        h += "<div class=fld><label for=pwIn>Password</label><input type=password id=pwIn placeholder='Password' autocomplete=off maxlength=64></div>";
        h += "</div>";
        h += "<div class=btns><button type=submit class='btn btn-p' id=btnSave>Save & Connect</button></div>";
        h += "<div class=toast id=toast></div>";
        h += "</form>";
        h += "</div>";

        // Card: Saved Networks
        h += "<div class=crd>";
        h += "<div class=crd-hd style=\"display:flex;align-items:center;justify-content:space-between\"><span>Saved Networks (<span id=savedCount>0</span>/3)</span>";
        h += "<button type=button class=fw-dl onclick='return doForgetAll()'>Clear all</button></div>";
        h += "<div id=savedList><div class=fw-empty>No saved networks</div></div>";
        h += "</div>";

        // Card: Local firmware update. One flow, one file: the operator picks any .bin
        // and it is flashed straight to THIS board over the setup network. No server,
        // no internet, and the file name does not matter. The image is checked for this
        // board's hardware tag before it is committed (see ota_updater.h).
        h += "<div class=crd>";
        h += "<div class=crd-hd>Firmware Update (local, this board only)</div>";
        h += "<div class=rw><div class=rw-l>Running</div><div class=rw-r id=otaCur>---</div></div>";
        h += "<div class=rw><div class=rw-l>Update endpoint</div><div class=rw-r id=otaState>checking...</div></div>";
        h += "<div class=fld style='margin-top:10px'><label for=otaFile>Firmware file (any .bin, any name)</label>";
        h += "<input type=file id=otaFile></div>";
        h += "<progress id=otaProg max=100 value=0 style='display:none;width:100%;height:10px;margin-top:10px'></progress>";
        h += "<div class=btns><button type=button class='btn btn-p' id=otaBtn onclick='return doLocalOta()'>Upload &amp; Flash</button></div>";
        h += "<div class=toast id=otaMsg></div>";
        h += "<div style='font-size:12px;color:#8e8e93;margin-top:8px;line-height:1.5'>The board restarts when the upload finishes. Keep this page open and stay near the board. A file for a different board is rejected automatically.</div>";
        h += "</div>";

        h += "</div>"; // end pan0

        // === Panel 1: Live Monitor ===
        h += "<div class='pan' id=pan1>";
        h += WebDashboard::buildHtml();
        h += "</div>";
        if (h.failed()) return;

        // === Panel 2: Settings ===
        h += "<div class='pan' id=pan2>";
        h += WebDashboard::buildSettingsHtml();
        h += "</div>";
        if (h.failed()) return;

        // === Panel 3: Log ===
        h += "<div class='pan' id=pan3>";
        h += WebDashboard::buildLogHtml();
        h += "</div>";
        if (h.failed()) return;

        h += "<script>";

        // ---- helpers ----
        h += "function $i(i){return document.getElementById(i)}";
        h += "function esc(s){return s.replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;')}";

        // ---- load info + saved networks ----
        h += "function rs(r){";
        h += "if(r==15||r==204||r==2||r==3||r==4)return 'Wrong password or auth failed';";
        h += "if(r==201)return 'Network not found (out of range)';";
        h += "if(r==202)return 'Auth rejected by the access point';";
        h += "if(r==203)return 'Association failed';";
        h += "if(r==205)return 'Connection failed';";
        h += "if(r==210||r==211||r==212)return 'The router security level was rejected (WPA/WPA3 mismatch)';";
        h += "if(r==13||r==23)return 'The router rejected the login (802.11 auth failure)';";
        h += "if(r==254)return 'Associated but no IP address (DHCP failed)';";
        h += "if(r==200||r==8)return 'Lost the access point (beacon timeout)';";
        h += "if(r==255)return 'No answer from the network (timeout)';";
        h += "return 'Reason '+r}";
        h += "function loadI(){";
        h += "var x=new XMLHttpRequest();";
        h += "x.open('GET','/api/info');";
        h += "x.onload=function(){";
        h += "if(x.status!=200)return;";
        h += "try{var d=JSON.parse(x.responseText)}catch(e){return}";
        h += "$i('apN').textContent=d.ap||'---';";
        h += "var s=$i('staS');";
        h += "if(d.staStatus=='connected'){";
        h += "s.innerHTML='<span class=tag tag-gr>Connected</span>';";
        h += "$i('staN').textContent=d.sta;$i('staI').textContent=d.ip;";
        // When Wi-Fi is fine, the interesting error is the publish outcome: it tells
        // the operator whether the meter is actually reaching the server.
        h += "var se='';";
        h += "if(d.srv>=200&&d.srv<300)se='';";
        h += "else if(d.srvErr)se=d.srvErr;";
        h += "else if(d.srv>0)se='HTTP '+d.srv;";
        h += "else if(d.srv<0)se='transport error';";
        h += "$i('staE').textContent=se||'---';";
        h += "}else if(d.staStatus=='connecting'){";
        h += "s.innerHTML='<span class=tag tag-bl>Connecting...</span>';";
        h += "$i('staN').textContent=d.sta;$i('staI').textContent='---';$i('staE').textContent='---';";
        h += "}else if(d.staStatus=='off'){";
        // Server mode: the station link is deliberately off while this page is up.
        h += "s.innerHTML='<span class=tag tag-gy>Off (server mode)</span>';";
        h += "$i('staN').textContent='---';$i('staI').textContent='---';";
        h += "$i('staE').textContent='publishing paused';";
        h += "}else{";
        h += "s.innerHTML='<span class=tag tag-rd>Disconnected</span>';";
        h += "$i('staN').textContent='---';$i('staI').textContent='---';";
        h += "$i('staE').textContent=(d.reason&&d.reason!=0)?rs(d.reason):'---';";
        // Raw driver state next to the reason: wst is the Arduino wl_status_t, assoc means
        // \"associated but no IP yet\". It makes a screenshot diagnosable without USB.
        h += "if(d.wst!==undefined&&d.wst!==6){$i('staE').textContent+=' ['+d.wst+(d.assoc?' assoc':'')+']'}";
        h += "}";
        h += "if(d.saved){";
        h += "$i('savedCount').textContent=d.saved.length;";
        h += "var L=$i('savedList');L.innerHTML='';";
        h += "if(!d.saved.length){L.innerHTML='<div class=fw-empty>No saved networks</div>'}";
        h += "for(var i=0;i<d.saved.length;i++){";
        h += "var n=d.saved[i];";
        h += "var li=document.createElement('div');li.className='fw-li';";
        h += "li.innerHTML=";
        h += "'<span class=fw-nm>'+esc(n.ssid)+'</span>'";
        h += "+(n.last?'<span class=fw-bd>Connected</span>':'')";
        h += "+'<button class=fw-dl onclick=doForget(\"'+esc(n.ssid)+'\")>Delete</button>';";
        h += "L.appendChild(li)}";
        h += "}";
        // Running build next to the upload box, so the operator can prove what is installed.
        h += "if($i('otaCur'))$i('otaCur').textContent=(d.build||'---')+' ('+(d.hw||'---')+')';";
        h += "};x.send()}";

        // ---- local firmware upload (this board only) ----
        // Deliberately emitted in its OWN <script> block at the end of the page: a syntax
        // error anywhere else on this (large) page used to disable the flash button
        // completely and silently. See the block after the main script.

        // ---- select scanned network ----
        h += "function selectNet(s){$i('ssidIn').value=s;$i('pwIn').focus()}";

        // ---- scan WiFi ----
        h += "function scanWiFi(){";
        h += "var b=$i('scanBtn'),r=$i('scanResult'),l=$i('scanList');";
        h += "b.disabled=true;r.innerHTML='Scanning...';l.innerHTML='';";
        h += "var x=new XMLHttpRequest();";
        h += "x.open('GET','/api/scan');";
        h += "x.onload=function(){b.disabled=false;";
        h += "if(x.status!=200){r.innerHTML='<span class=toast er>Scan failed</span>';return}";
        h += "try{var nets=JSON.parse(x.responseText)}catch(e){r.innerHTML='<span class=toast er>Parse error</span>';return}";
        h += "if(!nets.length){r.innerHTML='<span class=toast wa>No networks found</span>';return}";
        h += "r.innerHTML='<span class=toast ok>Found '+nets.length+' network(s)</span>';";
        h += "var html='';";
        h += "for(var i=0;i<nets.length;i++){";
        h += "var n=nets[i],rssi=n.r;";
        h += "var pc=Math.min(100,Math.max(0,2*(rssi+100)));";
        h += "var bars= pc<25?1: pc<50?2: pc<75?3:4;";
        h += "var co= pc<25?'#ef4444': pc<50?'#f59e0b': pc<75?'#22c55e':'#16a34a';";
        h += "html+='<div class=net-item onclick=\\'selectNet(\\\"'+esc(n.s)+'\\\")\\'>';";
        h += "html+='<div style=display:flex;justify-content:space-between;align-items:center>';";
        h += "html+='<span>'+esc(n.s)+'</span>';";
        h += "html+='<div style=display:flex;align-items:center;gap:6px>';";
        h += "html+='<div style=display:flex;align-items:flex-end;height:18px;gap:2px>';";
        h += "for(var j=0;j<4;j++){";
        h += "var bh=(j+1)*4;";
        h += "html+='<div style=width:5px;height:'+bh+'px;border-radius:1px;background:'+(j<bars?co:'#e5e7eb')+'></div>'";
        h += "}";
        h += "html+='</div>';";
        h += "html+='<span style=font-size:13px;font-weight:600;color:'+co+'>'+pc+'%</span>';";
        h += "html+='</div></div></div>'";
        h += "}";
        h += "l.innerHTML=html";
        h += "};";
        h += "x.onerror=function(){b.disabled=false;r.innerHTML='<span class=toast er>Request failed</span>'};";
        h += "x.send()}";

        // ---- save & connect ----
        h += "function doSave(e){";
        h += "e.preventDefault();";
        h += "var ss=$i('ssidIn').value.trim();";
        h += "var pw=$i('pwIn').value;";
        h += "var t=$i('toast');var b=$i('btnSave');";
        h += "if(!ss){t.textContent='SSID is required';t.className='toast er';return}";
        h += "t.textContent='Saving and connecting to '+ss+'...';t.className='toast wa';b.disabled=true;";
        h += "var x=new XMLHttpRequest();";
        h += "x.open('POST','/api/connect');";
        h += "x.setRequestHeader('Content-Type','application/json');";
        h += "x.onload=function(){";
        h += "b.disabled=false;";
        h += "var d=null;try{d=JSON.parse(x.responseText)}catch(e){}";
        h += "if(!d||!d.ok){t.textContent=(d&&d.msg)?d.msg:'Could not start the connection';t.className='toast er';loadI();return}";
        h += "t.textContent='Saved. Client mode starts now - this setup network switches off. Check the device display.';t.className='toast ok';";
        h += "if(d.saved===false)t.textContent='Saved in RAM only (flash write failed) - client mode starts now, this AP switches off.';";
        h += "loadI();";
        h += "};";
        h += "x.onerror=function(){t.textContent='Network error - is the device still reachable?';t.className='toast er';b.disabled=false};";
        h += "x.send(JSON.stringify({ssid:ss,password:pw}));return false}";

        // ---- forget ----
        h += "function fwToast(m,cls){var t=$i('toast');if(!t)return;t.textContent=m;t.className='toast '+(cls||'ok')}";
        h += "function doForget(ss){";
        h += "if(!confirm('Remove \"'+ss+'\" from saved networks?'))return;";
        h += "var x=new XMLHttpRequest();";
        h += "x.open('POST','/api/forget');";
        h += "x.setRequestHeader('Content-Type','application/json');";
        h += "x.onload=function(){var d=null;try{d=JSON.parse(x.responseText)}catch(e){};";
        h += "if(d&&d.ok===false)fwToast(d.msg||'Could not save the change','er');";
        h += "else fwToast('Removed \"'+ss+'\"','ok');loadI()};";
        h += "x.onerror=function(){fwToast('Request failed','er')};";
        h += "x.send(JSON.stringify({ssid:ss}));return false}";
        h += "function doForgetAll(){";
        h += "if(!confirm('Remove ALL saved networks?'))return;";
        h += "var x=new XMLHttpRequest();";
        h += "x.open('POST','/api/forget-all');";
        h += "x.onload=function(){var d=null;try{d=JSON.parse(x.responseText)}catch(e){};";
        h += "if(d&&d.ok===false)fwToast(d.msg||'Could not save the change','er');";
        h += "else fwToast('All saved networks removed','ok');loadI()};";
        h += "x.onerror=function(){fwToast('Request failed','er')};";
        h += "x.send();return false}";

        // ---- tab switcher (3 tabs) ----
        h += "var _tabLabels=['WiFi Setup','Live Monitor','Settings','System Log'];";
        h += "function swTab(i){";
        h += "stopMon();stopCfg();stopLog();";
        h += "for(var j=0;j<4;j++){";
        h += "document.getElementById('pan'+j).className='pan'+(j==i?' act':'');";
        h += "document.getElementById('t'+j).className='tab'+(j==i?' act':'');";
        h += "}";
        h += "if(i==1)startMon();else if(i==2)startCfg();else if(i==3)startLog();";
        h += "}";

        h += "\n// === Monitor JS ===\n";
        h += WebDashboard::buildJs();
        if (h.failed()) return;
        h += "\n// === Settings JS ===\n";
        h += WebDashboard::buildSettingsJs();
        h += "\n// === Log JS ===\n";
        h += WebDashboard::buildLogJs();
        if (h.failed()) return;

        // ---- live clock ----
        // ONLY server time. No browser fallback. If no server → warning.
        h += "var _ptDate='',_ptH=0,_ptM=0,_ptS=0,_ptTick=0,_ptParsed='',_ptGot=false;";
        h += "var _sh=['0','1','2','3','4','5','6','7','8','9'];";
        h += "var _fn=function(v){return String(v).split('').map(function(c){return _sh[parseInt(c)]||c}).join('')};";
        h += "function updateClock(){";
        h += "if(_persianTime&&_persianTime!==_ptParsed){";
        h += "_ptParsed=_persianTime;_ptGot=true;";
        h += "var t=_persianTime.split(' ');var dp='',tp='';";
        h += "if(t.length>=2){dp=t[0];tp=t[1]}else{tp=t[0]||''}";
        h += "_ptDate=dp;";
        h += "var p=tp.split(':');";
        h += "if(p.length>=2){_ptH=parseInt(p[0])||0;_ptM=parseInt(p[1])||0;_ptS=p.length>2?(parseInt(p[2])||0):0;_ptTick=0}";
        h += "_persianTime=''}";
        h += "if(_ptGot){";
        h += "var h=_ptH,m=_ptM,s=_ptS+_ptTick;";
        h += "if(s>=60){s-=60;m++}if(m>=60){m-=60;h++}if(h>=24)h=0;";
        h += "_ptTick++;";
        h += "$i('liveClock').textContent=(_ptDate?_ptDate+' ':'')+_fn(h)+':'+_fn(m)+':'+_fn(s);";
        h += "}else{";
        h += "$i('liveClock').innerHTML='<span style=color:#ff9500>&#9888; Connect to server for time</span>';}";
        h += "}";
        h += "updateClock();setInterval(updateClock,1000);loadI();_poll(5000,loadI);";
        // Returning to the tab refreshes immediately instead of waiting for the next tick.
        h += "document.addEventListener('visibilitychange',function(){if(document.hidden)return;";
        h += "if(_monInt){loadMon();loadEnergy()}if(_cfgInt){loadCfg()}if(_logInt){loadLogs()}loadI()});";

        h += "</script>";

        // ── Local OTA, isolated ──────────────────────────────────────────────────
        // Own <script> block (see above) and no confirm() dialog: a blocked dialog made
        // the button do nothing at all. Every outcome - probe, progress, rejection,
        // dropped link, restart - writes a visible message.
        h += "<script>";
        h += "(function(){";
        h += "var B=document.getElementById('otaBtn'),F=document.getElementById('otaFile'),";
        h += "T=document.getElementById('otaMsg'),P=document.getElementById('otaProg'),";
        h += "C=document.getElementById('otaCur'),S=document.getElementById('otaState');";
        h += "function say(m,c){if(T){T.textContent=m;T.className='toast '+(c||'ok')}}";
        h += "function btn(t,d){if(B){B.textContent=t;B.disabled=!!d}}";
        h += "function bar(p){if(!P)return;if(p===null){P.style.display='none';P.value=0}else{P.style.display='block';P.value=p}}";
        h += "function setS(m){if(S)S.textContent=m}";
        h += "var before='',busy=false;";
        // Called after a dropped connection: the board may simply have restarted, which
        // is the SUCCESS path. Ask it who it is now instead of reporting a false failure.
        h += "function cameBack(){var n=0;function again(){if(n<10){setTimeout(tick,2500)}else{bar(null);btn('Upload & Flash',false);setS('unreachable');say('No answer from the board. Reload this page; if it stays silent, power-cycle the board.','er')}}";
        h += "function tick(){n++;var g=new XMLHttpRequest();g.open('GET','/api/info');g.timeout=5000;";
        h += "g.onload=function(){var d=null;try{d=JSON.parse(g.responseText)}catch(e){}";
        h += "if(!d||!d.build){again();return}";
        h += "var now=d.build+' ('+(d.hw||'?')+')';if(C)C.textContent=now;setS('ready');bar(null);btn('Upload & Flash',false);";
        h += "if(before&&now!==before){bar(100);say('Update finished. The board is back with '+now,'ok')}";
        h += "else{say('The board is back and still reports '+now+'. If you expected a new version, check the file you picked.','wa')}};";
        h += "g.onerror=again;g.ontimeout=again;try{g.send()}catch(e){again()}}tick()}";
        // Readiness probe: proves the update endpoint of THIS build is alive before the
        // operator commits a 1.4 MB upload.
        h += "var q=new XMLHttpRequest();q.open('POST','/api/ota-upload');";
        h += "q.setRequestHeader('Content-Type','application/octet-stream');q.timeout=15000;";
        h += "q.onload=function(){var d=null;try{d=JSON.parse(q.responseText)}catch(e){}";
        h += "if(d&&d.ready){if(C)C.textContent=(d.build||'?')+' ('+(d.hw||'?')+')';setS('ready');say('Ready. Pick the .bin file and press Upload & Flash.','ok')}";
        h += "else if(d&&d.msg){setS('reachable');say('Update endpoint reachable: '+d.msg,'wa')}";
        h += "else{setS('not available');say('This build has no working update endpoint (HTTP '+q.status+'). Reload the page; if it persists, flash over USB once.','er')}};";
        h += "q.onerror=function(){setS('unreachable');say('The board did not answer the update probe. Reload the page.','er')};";
        h += "q.ontimeout=function(){setS('timeout');say('The update probe timed out. Reload the page.','er')};";
        h += "try{q.send(new Blob([]))}catch(e){setS('unsupported');say('This browser cannot send the probe; the upload may still work.','wa')}";
        h += "window.doLocalOta=function(){try{";
        h += "if(busy)return false;";
        h += "if(!F||!F.files||!F.files.length){say('Choose a firmware file first','er');return false}";
        h += "var f=F.files[0];if(!f.size){say('That file is empty','er');return false}";
        h += "busy=true;before=C?C.textContent:'';btn('Uploading...',true);bar(0);";
        h += "say('Uploading '+f.name+' ('+Math.round(f.size/1024)+' KB). Keep this page open.','wa');";
        h += "var x=new XMLHttpRequest();x.open('POST','/api/ota-upload');";
        h += "x.setRequestHeader('Content-Type','application/octet-stream');x.timeout=300000;";
        h += "x.upload.onprogress=function(e){if(!e.lengthComputable)return;var p=Math.round(e.loaded*100/e.total);bar(p);";
        h += "say('Uploading '+p+'% - '+Math.round(e.loaded/1024)+' of '+Math.round(e.total/1024)+' KB','wa')};";
        h += "x.onload=function(){busy=false;var d=null;try{d=JSON.parse(x.responseText)}catch(e){}";
        h += "if(d&&d.ok){bar(100);btn('Done - restarting',true);say(d.msg||'Firmware written. The board restarts now.','ok');return}";
        h += "bar(null);btn('Upload & Flash',false);";
        h += "var m=(d&&d.msg)?d.msg:('Upload rejected (HTTP '+x.status+')');";
        h += "if(!d&&x.responseText)m+=' - '+x.responseText.substring(0,120);say(m,'er')};";
        h += "x.onerror=function(){busy=false;bar(null);setS('restarting?');";
        h += "say('Upload interrupted - the board restarted or the link dropped. Checking whether it came back...','wa');cameBack()};";
        h += "x.ontimeout=function(){busy=false;bar(null);btn('Upload & Flash',false);say('Upload timed out. Try again with the phone closer to the board.','er')};";
        h += "x.send(f)}catch(e){busy=false;bar(null);btn('Upload & Flash',false);say('Cannot start the upload: '+e,'er')}";
        h += "return false};";
        h += "})();";
        h += "</script></div></body></html>";
    }
};

WiFiConfigManager* WiFiConfigManager::_instance = nullptr;

#endif





