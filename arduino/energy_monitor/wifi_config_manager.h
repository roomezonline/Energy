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
#include "alarm_manager.h"
#include "outage_buffer.h"
#include "energy_tracker.h"
#include "ota_updater.h"
#include "web_dashboard.h"
#include "phase_combiner.h"

extern ConfigManager configManager;
extern AlarmManager  alarmManager;
extern OutageBuffer  outageBuffer;
extern EnergyTracker energyTracker;
extern OTAUpdater    otaUpdater;
extern PhaseCombiner combiner;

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

        _loadNetworks();

        // Always run AP + STA together
        WiFi.mode(WIFI_AP_STA);
        // Order matters: esp_wifi_set_ps() only takes effect once the radio is
        // initialised, so this must run AFTER WiFi.mode(). Called before it (as the
        // boot sequence used to do) the call silently fails and the driver keeps its
        // default modem sleep — which drops the link when the display sleeps.
        WiFi.setSleep(false);
        WiFi.setTxPower(WIFI_POWER_19_5dBm);

        // Keep the driver's STA/AP config in RAM instead of NVS. By default every
        // WiFi.begin() writes the credentials to the 20 KB "nvs" partition; after enough
        // attempts that partition fragments, esp_wifi_set_config() starts failing with
        // ESP_ERR_NVS_NOT_ENOUGH_SPACE (0x1105) and WiFi.begin() refuses every network
        // without ever reaching the radio. Credentials live in our own "wificfg" list, so
        // the driver does not need to persist anything.
        esp_wifi_set_storage(WIFI_STORAGE_RAM);

        WiFi.softAPConfig(IPAddress(192, 168, 4, 1), IPAddress(192, 168, 4, 1), IPAddress(255, 255, 255, 0));
        WiFi.softAP(AP_SSID.c_str(), AP_PASSWORD.length() > 0 ? AP_PASSWORD.c_str() : nullptr, 6);
        delay(100);
        _portalActive = false;
        _server.begin();

        LOGF("AP '%s' active on 192.168.4.1\n", AP_SSID.c_str());

        // Try saved networks (async, non-blocking)
        if (!_networks.empty()) {
            _tryStoredNetworks();
        } else {
            LOGD("No saved networks. AP ready for configuration.");
        }
        return WiFi.status() == WL_CONNECTED;
    }

    void loop() {
        _pollConnect();
        _handleClient(); // always serve HTTP (live data API)
        if (_portalActive) {
            _dns.processNextRequest();
        }
    }

    bool isConnected() {
        // We trust the event-driven state machine over WiFi.status() polling
        return _staState == STA_CONNECTED;
    }
    String getIP() const { return _localIP; }
    bool isPortalActive() const { return _portalActive; }

    /// True once after someone opened/refreshed the web dashboard. Opening a page (not
    /// the background /api/live polling) is operator activity, so the main loop uses
    /// this to wake the OLED out of its display-only standby.
    bool consumeUiActivity() {
        bool seen = _uiActivity;
        _uiActivity = false;
        return seen;
    }
    void setLiveDataRef(EnergyData* ref) { _liveDataRef = ref; }
    void startCaptivePortal() {
        if (_portalActive) return;
        _dns.start(53, "*", IPAddress(192, 168, 4, 1));
        _portalActive = true;
        LOGF("Captive portal started on 192.168.4.1\n");
    }
    int getStaState() const { return _staState; }
    String getConnectingSsid() const { return _connectingSsid; }

    void autoReconnect() {
        if (_networks.empty()) return;
        if (_staState == STA_CONNECTED || _staState == STA_CONNECTING) return;

        // On disconnect event, try all networks async
        _tryStoredNetworks();
    }

private:
    enum WiFiState { STA_IDLE, STA_CONNECTING, STA_CONNECTED, STA_DISCONNECTED };

    std::vector<StoredNetwork> _networks;
    bool _connected = false;
    bool _portalActive = false;
    String _localIP;
    bool _uiActivity = false;     // set by a dashboard page request, consumed by loop()

    WiFiState _staState = STA_IDLE;
    String _connectingSsid;
    unsigned long _connectStart = 0;
    unsigned long _connectTimeout = 0;
    unsigned long _lastFailTime = 0;
    int _connectRetryCount = 0;
    size_t _nextNetworkIndex = 0;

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
        _connectTimeout = 0;

        // Re-assert full power now that the driver is up and associated: its default
        // modem sleep must never come back, because standby is display-only and the
        // meter has to keep publishing and serving the web UI.
        WiFi.setSleep(false);

        _markLastConnected(WiFi.SSID());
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
            // Start over from the preferred network instead of resuming mid-rotation.
            _connectRetryCount = 0;
        } else if (_staState == STA_CONNECTING) {
            LOGF("[WIFI] Connection to %s failed (reason %d)\n", _connectingSsid.c_str(), reason);
            _connectRetryCount++;
        }
        _staState = STA_DISCONNECTED;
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
            _lastDisconnectReason = 255;
            _lastFailTime = millis();
            _staState = STA_DISCONNECTED;
            _connectingSsid = "";
            return false;
        }
        return true;
    }

    // Must be called from loop() — handles timeout + auto-retry
    void _pollConnect() {
        if (_staState == STA_CONNECTING) {
            // Safety net: never depend on the GOT_IP event alone. If the driver is
            // already connected with an address, adopt it (events can be missed when
            // the radio is busy serving the AP).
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
                if (ws == WL_CONNECT_FAILED)        _lastDisconnectReason = 15;   // auth failure
                else if (ws == WL_NO_SSID_AVAIL)    _lastDisconnectReason = 201;  // not in range
                else if (ws == WL_CONNECTION_LOST)  _lastDisconnectReason = 200;
                // 254 = associated but DHCP never answered; 255 = no association at all.
                else _lastDisconnectReason = _associated ? 254 : 255;
                _lastFailTime = millis();
                _connectRetryCount++;
                _staState = STA_DISCONNECTED;
            }
            return;
        }

        // Auto-retry: if disconnected for >3s, start with the last network that actually
        // connected, then rotate through the rest. A newly saved but never-tested network
        // therefore cannot starve the link that was working.
        if (_staState == STA_DISCONNECTED && !_networks.empty()) {
            if (millis() - _lastFailTime > 3000) {
                size_t n = _networks.size();
                size_t base = _preferredIndex();
                _nextNetworkIndex = (_connectRetryCount <= 1) ? base
                                                              : ((base + (_connectRetryCount - 1)) % n);
                if (_nextNetworkIndex >= n) _nextNetworkIndex = 0;
                StoredNetwork& net = _networks[_nextNetworkIndex];
                LOGF("[WIFI] Auto-retry #%d: trying %s\n", _connectRetryCount, net.ssid.c_str());
                _beginConnectAsync(net.ssid, net.password, 12000);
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

    void _restartSta() {
        WiFi.disconnect(false, true);
        delay(10);
        WiFi.mode(WIFI_AP_STA);
        delay(10);
        _staState = STA_IDLE;
    }

    // Try stored networks one by one (async) — the last successful connection first,
    // then every other saved network in order. Returns true if an attempt started.
    bool _tryStoredNetworks() {
        size_t n = _networks.size();
        if (n == 0) return false;
        size_t start = _preferredIndex();
        for (size_t k = 0; k < n; k++) {
            size_t i = (start + k) % n;
            LOGF("Trying %s ... ", _networks[i].ssid.c_str());
            if (_beginConnectAsync(_networks[i].ssid, _networks[i].password, 8000)) {
                return true;  // first async attempt started
            }
        }
        return false;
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

    // ================ Captive Portal ================

    void _startCaptivePortal() {
        WiFi.mode(WIFI_AP_STA);
        WiFi.setSleep(false);
        WiFi.setTxPower(WIFI_POWER_19_5dBm);
        WiFi.softAPConfig(IPAddress(192, 168, 4, 1), IPAddress(192, 168, 4, 1), IPAddress(255, 255, 255, 0));
        WiFi.softAP(AP_SSID.c_str(), AP_PASSWORD.length() > 0 ? AP_PASSWORD.c_str() : nullptr, 6);
        delay(100);
        _portalActive = true;

        _dns.start(53, "*", IPAddress(192, 168, 4, 1));
        _server.begin();

        LOGF("Captive portal started. Connect to AP '%s'\n", AP_SSID.c_str());
        LOGF("AP IP: 192.168.4.1\n");
    }

    void _stopCaptivePortal() {
        _dns.stop();
        _server.stop();
        WiFi.softAPdisconnect(true);
        _portalActive = false;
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
        WiFiClient client = _server.available();
        if (!client) return;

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
        const unsigned long kFirstByte  = 400;    // preconnect: nothing sent at all
        const unsigned long kHeaderWait = 1500;   // partial request already arriving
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

        // A real page request (not the dashboard's /api/live polling) means an operator
        // just opened or refreshed the UI, so the display should wake from standby.
        if (!_requestPath.startsWith("/api/")) _uiActivity = true;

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
        String apIP = WiFi.softAPIP().toString();
        String staIP = _connected ? WiFi.localIP().toString() : "---";
        String staSSID = _connected ? WiFi.SSID() : (_connectingSsid.length() ? _connectingSsid : "---");
        String staStatus = _connected ? "connected" : (_staState == STA_CONNECTING ? "connecting" : "disconnected");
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
                ",\"srvErr\":\"" + _escapeJson(configManager.getServerStatusErr()) + "\"}";

        _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                          String(json.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + json;
    }

    void _handleLive() {
        String json;
        if (_liveDataRef) {
            String alarmsJson = alarmManager.getRecentJson();
            json = WebDashboard::dataToJson(*_liveDataRef, configManager.isServerReachable(), alarmsJson, configManager.getPhaseCount());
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
    // what the meters actually measure. `pf` is the module's own register;
    // `cpf` is P/(V·I) computed from the same raw numbers for comparison, and
    // `age` is how long ago that phase was read (ms, -1 = never).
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
        j += ",\"cal\":{\"i\":" + WebDashboard::_num(g_cal.current, 4) +
             ",\"p\":" + WebDashboard::_num(g_cal.power, 4) +
             ",\"pf\":" + WebDashboard::_num(g_cal.pf, 4) +
             ",\"e\":" + WebDashboard::_num(g_cal.energy, 4) +
             ",\"off\":" + WebDashboard::_num(g_cal.offset, 4) + "}";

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
        if (_requestMethod == "POST") {
            // Save config from web UI
            configManager.applyConfigJson(_postBody);
            String resp = configManager.toJson();
            _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                              String(resp.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + resp;
        } else {
            // GET — return current config
            String json = configManager.toJson();
            _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                              String(json.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + json;
        }
    }

    void _handleAlarms() {
        String json = alarmManager.getRecentJson();
        _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                          String(json.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + json;
    }

    void _handleAlarmsClear() {
        alarmManager.clearAll();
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
        alarmManager.clearAll();
        outageBuffer.clear();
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
        // ESP32 single radio: scan FAILS if STA is in "connecting" state (ESP_ERR_WIFI_STATE).
        // Even if our _staState says DISCONNECTED, internal ESP-IDF may be auto-retrying.
        // Fix: always disconnect STA before scan, then resume after.
        bool wasConnected = (_staState == STA_CONNECTED);
        bool wasConnecting = (_staState == STA_CONNECTING);

        WiFi.disconnect(false);
        _staState = STA_DISCONNECTED;
        delay(100);

        int n = WiFi.scanNetworks(true);
        if (n == WIFI_SCAN_FAILED) {
            WiFi.disconnect(false);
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

        // Resume STA connection if we interrupted it — but never override an attempt the
        // operator started while the scan was running (the portal stays usable during it).
        if (_staState == STA_DISCONNECTED && (wasConnecting || wasConnected)) {
            _connectRetryCount = 0;           // retry the preferred network first
            _lastFailTime = millis() - 3000;  // triggers immediate retry in _pollConnect
        }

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
            json = "{\"status\":\"idle\",\"version\":\"" CURRENT_VERSION "\"}";
        }
        _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                          String(json.length()) + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n" + json;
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
        // operator's current choice. The attempt below is forced and immediate; if it
        // fails, automatic retry falls back to the last network that actually worked.
        bool saved = _saveNetwork(ssid, password);
        _connectRetryCount = 0;
        _nextNetworkIndex = 0;

        // force=true: an explicit operator request always pre-empts whatever attempt is
        // currently in flight (this is the bug that made the portal answer
        // "Already connecting to <old ssid>" and ignore the new network).
        if (_beginConnectAsync(ssid, password, 20000, true)) {
            String resp = "{\"ok\":true,\"saved\":" + String(saved ? "true" : "false") +
                          ",\"ssid\":\"" + _escapeJson(ssid) +
                          "\",\"msg\":\"Connecting to " + _escapeJson(ssid) + "...\"}";
            _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " + String(resp.length()) + "\r\nConnection: close\r\n\r\n" + resp;
        } else {
            String resp = "{\"ok\":false,\"msg\":\"Could not start a connection to " + _escapeJson(ssid) + "\"}";
            _currentRequest = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " + String(resp.length()) + "\r\nConnection: close\r\n\r\n" + resp;
        }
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
        h += "}};x.send()}";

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
        h += "var _waitSeq=0;";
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
        h += "t.textContent='Connecting to '+ss+' - waiting for an IP address...';t.className='toast wa';";
        h += "if(d.saved===false)t.textContent='Connecting to '+ss+' (could not save it to flash - it will be lost on reset)';";
        h += "loadI();waitFor(ss,0,++_waitSeq);";
        h += "};";
        h += "x.onerror=function(){t.textContent='Network error - is the device still reachable?';t.className='toast er';b.disabled=false};";
        h += "x.send(JSON.stringify({ssid:ss,password:pw}));return false}";

        // Poll the real state after a manual request so the operator sees an honest
        // result (success IP, the actual failure reason, or a background retry).
        h += "function waitFor(ss,n,seq){";
        h += "if(seq!=_waitSeq)return;";
        h += "var x=new XMLHttpRequest();";
        h += "x.open('GET','/api/info');";
        h += "x.onload=function(){";
        h += "if(seq!=_waitSeq)return;";
        h += "var d=null;try{d=JSON.parse(x.responseText)}catch(e){}";
        h += "var t=$i('toast');";
        h += "if(d&&d.staStatus=='connected'){";
        h += "t.textContent='Connected to '+d.sta+' - IP '+d.ip;t.className='toast ok';";
        h += "$i('ssidIn').value='';$i('pwIn').value='';loadI();return}";
        h += "if(d&&d.staStatus=='disconnected'&&d.reason&&d.reason!=0){";
        h += "t.textContent='Could not connect to '+ss+': '+rs(d.reason)+'. The device keeps retrying.';t.className='toast er';loadI();return}";
        h += "if(n>=14){";
        h += "var why=(d&&d.reason)?rs(d.reason):'no answer yet';";
        h += "t.textContent='Not connected to '+ss+' yet ('+why+'). The device keeps retrying in the background.';t.className='toast er';loadI();return}";
        h += "if(d&&d.staStatus=='connecting'&&d.sta&&d.sta!=ss){";
        h += "t.textContent='Trying '+d.sta+'... your network '+ss+' is tried again next';t.className='toast wa'";
        h += "}";
        h += "setTimeout(function(){waitFor(ss,n+1,seq)},1500)";
        h += "};";
        h += "x.onerror=function(){if(seq!=_waitSeq)return;setTimeout(function(){waitFor(ss,n+1,seq)},1500)};";
        h += "x.send()}";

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

        h += "</script></div></body></html>";
    }
};

WiFiConfigManager* WiFiConfigManager::_instance = nullptr;

#endif





