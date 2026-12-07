
// ════════════════════════════════════════════════════════════════════════════
//  IDENTITY — قبل از هر فلش، همین چند خط را بررسی کنید
//
//  DEVICE_ID باید دقیقاً (حرف‌به‌حرف) با «شناسهٔ دستگاه» در سایت یکی باشد.
//  شمارهٔ دستگاه همان عدد انتهای شناسه است:  AYSAD-003  →  دستگاه شمارهٔ ۳
//
//  این شناسه فقط یک‌بار در NVS ذخیره می‌شود. برای دستگاه بعدی:
//    ۱) همین خط را عوض کنید،
//    ۲) در global.h مقدار g_saveDeviceId را یک‌بار true کنید،
//    ۳) فلش کنید و بعد دوباره false کنید.
// ════════════════════════════════════════════════════════════════════════════
#define DEVICE_ID "AYSAD-003"

// هنگام کامپایل در پنجرهٔ خروجی Arduino IDE چاپ می‌شود تا مطمئن شوید
// firmware درست را برای دستگاه درست می‌سازید.
// شناسهٔ دستگاه در همین فایل (DEVICE_ID) و در بوت دستگاه چاپ می‌شود؛
// دیگر هنگام کامپایل با #pragma message نمایش داده نمی‌شود.

#include "global.h"
#include <Preferences.h>
#include "wifi_config_manager.h"
#include "http_client.h"
#include "phase_combiner.h"
#include "config_manager.h"
#include "alarm_manager.h"
#include "outage_buffer.h"
#include "energy_tracker.h"
#include "ota_updater.h"
#include "temp_sensor.h"
#include "oled_display.h"
#include "esp_timer.h"

WiFiConfigManager wifiManager;
HttpClient        httpClient;
PhaseCombiner     combiner;
ConfigManager     configManager;
AlarmManager      alarmManager;
OutageBuffer      outageBuffer;
EnergyTracker     energyTracker;
OTAUpdater        otaUpdater;
TempSensor        tempSensor;
OledDisplay       oledDisplay;
LogManager        logManager;
RtcManager        rtcManager;
EnergyData        _liveData;
unsigned long     lastPublish = 0;
unsigned long     lastRead = 0;
unsigned long     lastDisplay = 0;
unsigned long     _lastRadioGuard = 0;      // periodic "no modem sleep" re-assert
bool              _wifiWasConnected = false;
bool              _lastOverheat = false;
bool              _lastHttpOk = false;
int               _publishFailCount = 0;    // drives the publish back-off while offline
unsigned long     _bootOtaAt = 0;           // deferred boot chores (see loop)
bool              _bootOtaDone = false;
unsigned long     _bootNtpAt = 0;
bool              _bootNtpDone = false;
unsigned long     _blueBlinkUntil = 0;
unsigned long     _lastTimeRetry = 0;      // last NTP fallback attempt while unsynced
bool              _resetExecuted = false;   // one-shot: don't re-run the server reset
bool              _resetAckPending = false; // keep acking until the server clears the flag


String          g_persianTime      = "";
bool            g_debugDisabled    = false;
CalibrationFactors g_cal;            // single set for all 3 phases
bool              g_calEnabled = true;  // default: ON
SensorType        g_sensorType = SENSOR_CLAMP;

// ------------------------------------------------------------
//  Reset diagnostics — RTC memory survives a panic/WDT reset.
//  The USB serial is remapped to PZEM3, so this is the only way to learn WHY the
//  board restarted and how long it had been running. Exposed at /api/info.
// ------------------------------------------------------------
#include "esp_attr.h"
RTC_NOINIT_ATTR uint32_t g_diagMagic;
RTC_NOINIT_ATTR uint32_t g_diagBootCount;
RTC_NOINIT_ATTR uint32_t g_diagResetReason;
RTC_NOINIT_ATTR uint32_t g_diagLastUptimeS;
RTC_NOINIT_ATTR uint32_t g_diagMinHeap;

static const uint32_t DIAG_MAGIC = 0x45434C31u;   // "ECL1"

// The default loop stack is 8 KB; the dashboard builder, TLS and the OLED/HTTP
// call chain fit, but only just. Doubling it removes a whole class of crashes.
size_t getArduinoLoopTaskStackSize(void) { return 16384; }

static unsigned long _lastDiagTick = 0;

// ============================================================
//  Device ID — NVS save/load
// ============================================================
void saveDeviceIdToNvs(const String& id) {
    Preferences prefs;
    prefs.begin("energyCfg", false);
    prefs.putString("deviceId", id);
    prefs.end();
    LOGF("[MAIN] Device ID saved to NVS: %s\n", id.c_str());
}

String loadDeviceIdFromNvs() {
    Preferences prefs;
    prefs.begin("energyCfg", true);
    String id = prefs.getString("deviceId", "");
    prefs.end();
    LOGF("[MAIN] Device ID loaded from NVS: '%s'\n", id.c_str());
    return id;
}


static unsigned long _rgbBootUntil = 0;
static unsigned long _rgbLastToggle = 0;
static int _rgbCycleStep = 0;
static bool _rgbOn = false;

static void _rgbSet(int r, int g, int b) {
    digitalWrite(RGB_R, r ? HIGH : LOW);
    digitalWrite(RGB_G, g ? HIGH : LOW);
    digitalWrite(RGB_B, b ? HIGH : LOW);
}

static void _rgbBoot() {
    _rgbSet(1, 1, 1);
    _rgbBootUntil = millis() + 2000;
}

static void _rgbLoop() {
    unsigned long now = millis();

    // Boot phase (2s white)
    if (_rgbBootUntil > 0) {
        if (now < _rgbBootUntil) { _rgbSet(1, 1, 1); return; }
        _rgbBootUntil = 0;
    }

    
    if (otaUpdater.isUpdateInProgress()) {
        if (now - _rgbLastToggle > 400) {
            _rgbLastToggle = now;
            _rgbCycleStep = (_rgbCycleStep + 1) % 3;
        }
        _rgbSet(_rgbCycleStep == 0 ? 1 : 0, _rgbCycleStep == 1 ? 1 : 0, _rgbCycleStep == 2 ? 1 : 0);
        return;
    }

   
    if (alarmManager.hasDisconnectAlarms() || alarmManager.hasCriticalAlarms()) {
        if (now - _rgbLastToggle > 300) { _rgbLastToggle = now; _rgbOn = !_rgbOn; }
        _rgbSet(_rgbOn ? 1 : 0, 0, 0);
        return;
    }

    
    if (alarmManager.hasWarningAlarms()) {
        if (now - _rgbLastToggle > 1000) { _rgbLastToggle = now; _rgbOn = !_rgbOn; }
        _rgbSet(_rgbOn ? 1 : 0, _rgbOn ? 1 : 0, 0);
        return;
    }

  
    if (_blueBlinkUntil > 0) {
        if (now < _blueBlinkUntil) { _rgbSet(0, 0, 1); return; }
        _blueBlinkUntil = 0;
    }

   
    if (!energyTracker.hasValidTime()) {
        if (now - _rgbLastToggle > 2000) { _rgbLastToggle = now; _rgbOn = !_rgbOn; }
        _rgbSet(_rgbOn ? 1 : 0, _rgbOn ? 1 : 0, _rgbOn ? 1 : 0);
        return;
    }

 
    if (!_lastHttpOk) {
        _rgbSet(1, 0, 0);
        return;
    }

   
    if (WiFi.status() == WL_DISCONNECTED) {
        if (now - _rgbLastToggle > 500) { _rgbLastToggle = now; _rgbOn = !_rgbOn; }
        _rgbSet(0, 0, _rgbOn ? 1 : 0);
        return;
    }

   
    if (!wifiManager.isConnected()) {
        if (now - _rgbLastToggle > 1000) { _rgbLastToggle = now; _rgbOn = !_rgbOn; }
        _rgbSet(_rgbOn ? 1 : 0, _rgbOn ? 1 : 0, 0);
        return;
    }

   
    _rgbSet(0, 1, 0);
}

// ------------------------------------------------------------
//  Firmware OTA handshake
// ------------------------------------------------------------
// The publish response carries a nested "firmware" object. Its keys are unique in that
// payload, so a small substring reader is enough (and avoids a JSON library on a
// memory-tight board). A null field is serialised as `"key":null`, which never matches
// the `"key":"` pattern used here for strings.
static String _jsonStringField(const String& json, const char* quotedKey) {
    int pos = json.indexOf(quotedKey);
    if (pos < 0) return "";
    pos += strlen(quotedKey);
    int end = json.indexOf('"', pos);
    if (end < 0) return "";
    return json.substring(pos, end);
}

/// Applies an update queued by the panel and delivered in this publish response.
/// Does nothing when the response carries no command.
static void _applyFirmwareCommand(const String& body) {
    String jobId  = _jsonStringField(body, "\"jobId\":\"");
    String url    = _jsonStringField(body, "\"url\":\"");
    String target = _jsonStringField(body, "\"target\":\"");
    String sha    = _jsonStringField(body, "\"sha256\":\"");
    if (jobId.length() == 0 || url.length() == 0) return;

    LOGF("[MAIN] Firmware command: job=%s target=%s\n", jobId.c_str(), target.c_str());
    otaUpdater.applyServerCommand(url, target, jobId, sha);
}

/// Copies the pending update outcome into the next publish. It stays staged until a
/// publish definitely reaches the server, so a flaky link cannot lose the result.
static void _stageFirmwareReport() {
    if (!otaUpdater.hasReport()) return;
    String status = otaUpdater.reportStatus();
    if (status.length() == 0) return;   // still "downloading" — nothing to report yet
    _liveData.otaJobId = otaUpdater.reportJobId();
    _liveData.otaStatus = status;
    _liveData.otaError = otaUpdater.reportError();
}

/// Drops the staged outcome once the server has acknowledged it. The version keeps
/// being sent separately on every publish, so history stays correct after the clear.
static void _clearStagedFirmwareReport() {
    _liveData.otaJobId = "";
    _liveData.otaStatus = "";
    _liveData.otaError = "";
}

void setup() {
    Serial.begin(115200);
    Serial.println("\n========================================");
    Serial.println("  Energy Monitor - ESP32 Client");
    Serial.println("========================================");

    // ---- reset diagnostics -------------------------------------------------
    if (g_diagMagic != DIAG_MAGIC) {
        // First boot after a power cycle: RTC memory was undefined.
        g_diagMagic = DIAG_MAGIC;
        g_diagBootCount = 0;
        g_diagLastUptimeS = 0;
        g_diagMinHeap = 0;
    }
    uint32_t prevUptime = g_diagLastUptimeS;
    uint32_t prevMinHeap = g_diagMinHeap;
    g_diagBootCount++;
    g_diagResetReason = (uint32_t)esp_reset_reason();
    g_diagLastUptimeS = 0;
    g_diagMinHeap = (uint32_t)ESP.getFreeHeap();

    LOGF("[DIAG] boot #%u  reset=%u (%s)  previous uptime=%us  previous min heap=%u\n",
         g_diagBootCount, g_diagResetReason, resetReasonName(g_diagResetReason),
         prevUptime, prevMinHeap);
    if (g_diagBootCount > 1 && g_diagResetReason != ESP_RST_POWERON && prevUptime < 600) {
        LOGF("[DIAG] WARNING: reset after only %us — looks like a crash loop\n", prevUptime);
    }

    // Radio power is configured inside wifiManager.begin(): setSleep() only works once
    // WiFi.mode() has initialised the driver. Auto-reconnect stays on for the whole run.
    WiFi.setAutoReconnect(true);

    pinMode(ALARM_LED, OUTPUT);
    digitalWrite(ALARM_LED, LOW);
    pinMode(RGB_R, OUTPUT);
    pinMode(RGB_G, OUTPUT);
    pinMode(RGB_B, OUTPUT);
    pinMode(DISPLAY_WAKE_PIN, INPUT_PULLDOWN);

    configManager.begin();
    configManager.loadCalibration();

    if (g_saveDeviceId) {
        saveDeviceIdToNvs(DEVICE_ID_DEFAULT);
        g_saveDeviceId = false;
    }
    g_deviceId = loadDeviceIdFromNvs();
    if (g_deviceId.length() == 0) {
        // Factory-fresh board (NVS erased, or first boot after flashing). Instead of
        // halting forever, fall back to the ID compiled into this file and persist it,
        // so a wiped meter can enrol itself without anyone touching the sketch.
        g_deviceId = DEVICE_ID_DEFAULT;
        saveDeviceIdToNvs(g_deviceId);
        LOGF("[MAIN] NVS had no device ID - using compiled ID '%s' and saving it\n",
             g_deviceId.c_str());
    }

    // Print the identity actually in use. NVS wins over the compiled value, so a
    // board flashed earlier can publish under a different ID than the file says;
    // that mismatch must be visible instead of silently billing the wrong meter.
    LOGF("[MAIN] Device ID in use: %s (compiled: %s)\n", g_deviceId.c_str(), DEVICE_ID);
    if (g_deviceId != DEVICE_ID) {
        LOGF("[MAIN] WARNING: NVS holds '%s' but the firmware was built for '%s'.\n",
             g_deviceId.c_str(), DEVICE_ID);
        LOGF("[MAIN] Data is published as '%s'. To change it: g_saveDeviceId = true, reflash, then false.\n",
             g_deviceId.c_str());
    }

    alarmManager.begin();
    outageBuffer.begin();
    energyTracker.begin();
    tempSensor.begin();
    rtcManager.begin();
    configTime(GMT_OFFSET_SEC, DAYLIGHT_OFFSET_SEC, "");
    otaUpdater.begin();
    oledDisplay.begin();
    otaUpdater.setDisplay(&oledDisplay);

    // Boot sequence: web address → device ID → WiFi search
    String webHost = API_BASE_URL;
    webHost.replace("https://", "");
    webHost.replace("http://", "");
    oledDisplay.showBootWeb(webHost);
    delay(2500);
    oledDisplay.showBootDeviceId(g_deviceId);
    delay(2500);

    combiner.setDeviceId(g_deviceId);

    httpClient.setLoopCallback([] { wifiManager.loop(); });

    
    wifiManager.begin();           // AP+STA + start trying saved networks
    wifiManager.setLiveDataRef(&_liveData);

    oledDisplay.setWifiStatus("Searching...", 0);
    LOGF("[MAIN] Scanning saved networks...\n");

    unsigned long wifiStart = millis();
    bool wifiConnected = false;
    int lastState = -1;
    String lastConnectingSsid = "";

    while (millis() - wifiStart < 20000) {
        wifiManager.loop();

        if (wifiManager.isConnected()) {
            wifiConnected = true;
            break;
        }

        int state = wifiManager.getStaState();
        String ssid = wifiManager.getConnectingSsid();

        if (state != lastState) {
            if (state == 1 && ssid.length() > 0) {
                lastConnectingSsid = ssid;
                oledDisplay.setWifiStatus(ssid, 1);
                LOGF("[MAIN] Trying %s...\n", ssid.c_str());
            } else if (lastState == 1 && (state == 0 || state == 3)) {
                oledDisplay.setWifiStatus(lastConnectingSsid, 3);
                LOGF("[MAIN] Failed: %s\n", lastConnectingSsid.c_str());
            } else if (state == 0 || state == 3) {
                oledDisplay.setWifiStatus("Searching...", 0);
            }
            lastState = state;
        }

        delay(50);
    }

   
    if (wifiConnected) {
        LOGF("[MAIN] Connected to %s (%s)\n", WiFi.SSID().c_str(), WiFi.localIP().toString().c_str());
        _wifiWasConnected = true;
        oledDisplay.setWifiStatus(WiFi.localIP().toString(), 2);
        delay(500);

        // Start server for live data API
        wifiManager.startCaptivePortal();

        // The OTA probe and the NTP fallback both block for seconds (HTTP GET, SNTP
        // wait). Running them here made the meter unreachable and silent right after
        // boot — and a meter with no PZEM data looked permanently dead. They are now
        // deferred into loop(), after the board is already publishing and serving.
        _bootOtaAt = millis() + 20000UL;
        _bootNtpAt = millis() + 45000UL;

        oledDisplay.setNormalMode();
    } else {
        LOGF("[MAIN] No saved network could be connected\n");
        LOGF("[MAIN] Starting captive portal...\n");
        wifiManager.startCaptivePortal();
        oledDisplay.setWifiStatus("", 4);  // "No connection — AP ready on 192.168.4.1"
        delay(1500);

        oledDisplay.setNormalMode();
        // Still schedule the checks: the network may connect from auto-retry later.
        _bootOtaAt = millis() + 20000UL;
        _bootNtpAt = millis() + 45000UL;
    }

    LOGF("[MAIN] API target: %s%s\n", API_BASE_URL.c_str(), API_ENDPOINT.c_str());
    LOGF("[MAIN] ========================================\n");
    LOGF("[MAIN] Remapping Serial for PZEM3...\n");
    Serial.flush();
    _rgbBoot();
    delay(50);
    combiner.beginPhaseC();
    g_debugDisabled = true;
}

void loop() {
    _rgbLoop();
    wifiManager.loop();
    otaUpdater.loop();

    // Opening/refreshing the web dashboard is operator activity: bring the face back.
    // This is display-only and never affects Wi-Fi or the HTTP server.
    if (wifiManager.consumeUiActivity()) {
        oledDisplay.wake();
    }

    unsigned long now = millis();

    // Standby must never cost the network link. The driver can fall back to its default
    // modem sleep after a reconnect, so re-assert full power periodically instead of
    // trusting the one call made at boot.
    if (now - _lastRadioGuard >= 10000) {
        _lastRadioGuard = now;
        WiFi.setSleep(false);
        WiFi.setAutoReconnect(true);
    }

    // Keep the crash record current: if the board dies, /api/info after the reboot
    // will show how long it survived and how low the heap had fallen.
    if (now - _lastDiagTick >= 5000) {
        _lastDiagTick = now;
        g_diagLastUptimeS = now / 1000;
        uint32_t h = (uint32_t)ESP.getFreeHeap();
        if (g_diagMinHeap == 0 || h < g_diagMinHeap) g_diagMinHeap = h;

        // One line a minute: enough to spot a leak on /api/logs, cheap enough to ignore.
        if (g_diagLastUptimeS % 60 < 5) {
            LOGF("[DIAG] up=%us heap=%u min=%u maxBlock=%u\n",
                 g_diagLastUptimeS, h, g_diagMinHeap, (uint32_t)ESP.getMaxAllocHeap());
        }
    }

    // Deferred boot chores. Both used to run inside setup() and blocked for up to
    // ~25 s (HTTP version probe + SNTP wait) before the loop ever ran: the web page
    // was not pumped and nothing was published, so a board without PZEM data looked
    // completely stuck. Telemetry never depends on either of them.
    if (!_bootOtaDone && wifiManager.isConnected() && _lastHttpOk && (long)(now - _bootOtaAt) >= 0) {
        _bootOtaDone = true;
        LOGF("[MAIN] === Deferred OTA check ===\n");
        if (otaUpdater.checkAndUpdate(true)) {
            LOGF("[MAIN] Update attempt started from deferred boot check\n");
        } else {
            LOGD("[MAIN] No update from version.txt\n");
        }
    }
    if (!_bootNtpDone && wifiManager.isConnected() && rtcManager.needsSync() &&
        (long)(now - _bootNtpAt) >= 0) {
        _bootNtpDone = true;
        _lastTimeRetry = now;   // the 5-minute fallback starts from this attempt
        LOGF("[MAIN] Clock still unknown — one NTP attempt (server time is preferred)\n");
        rtcManager.tryNtpSync();
        if (rtcManager.needsSync())
            LOGD("[MAIN] NTP failed — the next successful publish will set the clock\n");
    }

    // OLED refresh at fast cadence (slides + standby eyes animation)
    if (now - lastDisplay >= DISPLAY_REFRESH_MS) {
        lastDisplay = now;
        oledDisplay.loop(_liveData, _lastHttpOk);
    }

    // Wake display from standby when pin 25 goes HIGH
    if (digitalRead(DISPLAY_WAKE_PIN) == HIGH) {
        oledDisplay.wake();
    }

    if (now - lastRead >= 1000) {
        lastRead = now;

        // Read temperature every 5 seconds (before readOne to avoid cache overwrite)
        if (now % 5000 < 1000) {
            _liveData.temperature = tempSensor.read();
        }
        // readOne() returns _cache which resets temperature to 0 — save and restore
        float savedTemp = _liveData.temperature;
        // One phase per tick, so a missing meter can only ever cost a single Modbus
        // timeout here and never stalls the loop, the web server or publishing.
        unsigned long readStart = millis();
        _liveData = combiner.readOne();
        unsigned long readMs = millis() - readStart;
        _liveData.temperature = savedTemp;
        if (readMs > 400) LOGF("[MAIN] Sensor read took %lums (phase not answering?)\n", readMs);

        // A completed 15-second window that the server never saw is accumulated in the
        // outage buffer: the cumulative counter recovers the *energy* after reconnection,
        // but the demand-relevant peak would otherwise be lost for the whole blackout.
        if (combiner.takeWindowCompleted() && !configManager.isServerReachable()) {
            outageBuffer.addWindow(_liveData);
            outageBuffer.save();
        }

     
        float thresh = configManager.getTemperatureThreshold();
        if (savedTemp > thresh) {
            if (!_lastOverheat) { _lastOverheat = true; digitalWrite(ALARM_LED, HIGH); }
        } else if (savedTemp < thresh - 2.0f) {
            if (_lastOverheat) { _lastOverheat = false; digitalWrite(ALARM_LED, LOW); }
        }

        alarmManager.checkAlarms(_liveData, configManager);

        // Feed only readings that were actually obtained from the meter. The
        // tracker ignores disconnected samples, so a preserved (stale) energy
        // value can never be mistaken for a counter jump.
        energyTracker.update(0, _liveData.phaseA.energy, _liveData.phaseA.connected);
        energyTracker.update(1, _liveData.phaseB.energy, _liveData.phaseB.connected);
        energyTracker.update(2, _liveData.phaseC.energy, _liveData.phaseC.connected);

        // Publish the tracker's monotonic, calibrated cumulative counter — not
        // the raw PZEM register. The server derives consumption from successive
        // values, so this is the only quantity that may be sent as "energy".
        _liveData.phaseA.energy = energyTracker.energy(0);
        _liveData.phaseB.energy = energyTracker.energy(1);
        _liveData.phaseC.energy = energyTracker.energy(2);

        // True peaks: the tracker sees every 1 s sample, the server only sees one
        // snapshot per publish interval. Without this the dashboard peaks are
        // sampled peaks, not real ones (and used to stay 0 because nobody called it).
        energyTracker.updatePeaks(0, _liveData.phaseA.current, _liveData.phaseA.power);
        energyTracker.updatePeaks(1, _liveData.phaseB.current, _liveData.phaseB.power);
        energyTracker.updatePeaks(2, _liveData.phaseC.current, _liveData.phaseC.power);
    }

    
    if (!wifiManager.isConnected()) {
        _lastHttpOk = false;
        configManager.setServerReachable(false);
        return;
    }

    _wifiWasConnected = true;

    // If the clock is still unknown and the server cannot be reached, retry NTP
    // every 5 minutes. (When the server *is* reachable, the next successful
    // publish returns serverTime and fixes the clock — no NTP needed.)
    // A blocking attempt is harmless for energy: the PZEM counter keeps
    // counting and the tracker recovers the increment on the next read.
    if (rtcManager.needsSync() && !_lastHttpOk &&
        (millis() - _lastTimeRetry >= 300000UL)) {
        _lastTimeRetry = millis();
        LOGD("[MAIN] Clock unknown + server unreachable — retrying NTP\n");
        rtcManager.tryNtpSync();
    }

    // Publish cadence. A heartbeat goes out even when every phase is disconnected:
    // that is what keeps the meter "online" for the panel, keeps its clock set from
    // serverTime and lets remote commands (reset / OTA) arrive while the electrician
    // is still wiring the sensors.
    unsigned long interval = configManager.getPublishIntervalMs();
    if (interval < 5000UL) interval = PUBLISH_INTERVAL_MS;
    unsigned long retryInterval = interval;
    if (!_lastHttpOk) {
        // 3 s, 6 s, 12 s, 24 s, then the normal interval. Without this a dead
        // endpoint was retried every 3 s; each TLS handshake costs heap and blocks
        // the loop, which made the whole device feel frozen.
        int shift = _publishFailCount > 3 ? 3 : _publishFailCount;
        unsigned long backoff = 3000UL << shift;
        if (backoff < retryInterval) retryInterval = backoff;
    }
    if (now - lastPublish >= (_lastHttpOk ? interval : retryInterval)) {
        lastPublish = now;

        wifiManager.loop();

        // Copy computed deltas into live data for transmission
        _liveData.phaseA.delta = energyTracker.delta(0);
        _liveData.phaseB.delta = energyTracker.delta(1);
        _liveData.phaseC.delta = energyTracker.delta(2);
        _liveData.phaseA.peakCurrent = energyTracker.peakCurrent(0);
        _liveData.phaseA.peakPower = energyTracker.peakPower(0);
        _liveData.phaseB.peakCurrent = energyTracker.peakCurrent(1);
        _liveData.phaseB.peakPower = energyTracker.peakPower(1);
        _liveData.phaseC.peakCurrent = energyTracker.peakCurrent(2);
        _liveData.phaseC.peakPower = energyTracker.peakPower(2);
        _liveData.resetAck = _resetAckPending;

        // Key enrolment/recovery identity. The MAC is sent on every publish (once the clock
        // is trusted, so the channel is validated): a meter that lost its key, or whose key
        // was never approved, must be identifiable so the server can re-issue the derived key
        // and show the exchange in the admin panel. Withholding it when a key exists would
        // make a re-keyed meter indistinguishable from an impostor.
        const bool clockTrusted = rtcManager.getEpoch() >= MIN_VALID_EPOCH;
        _liveData.deviceMac = clockTrusted ? getDeviceMac() : String();

        // readOne() replaces the whole struct every second, so identity/OTA fields are
        // (re)filled here, immediately before serialising: the running image's version
        // plus any update outcome that still has to reach the server.
        _liveData.firmwareVersion = OTAUpdater::currentVersion();
        _stageFirmwareReport();

        // Outage peaks buffered while the link was down ride along with the catch-up
        // publish. The server merges them into the rows it writes for the gap and confirms
        // with outageAccepted, after which the buffer is cleared.
        if (outageBuffer.hasPending()) outageBuffer.populate(_liveData.outage);

        String json = _liveData.toJson();

        const bool anySensor = _liveData.phaseA.connected || _liveData.phaseB.connected ||
                               _liveData.phaseC.connected;
        if (!anySensor) {
            // Explicit heartbeat line: the board is alive and talking to the server even
            // though no PZEM answered. This is a valid state, not a failure.
            LOGF("[MAIN] Heartbeat (no PZEM data) up=%lus temp=%.1fC\n",
                 millis() / 1000, _liveData.temperature);
        }

        String responseBody;
        bool ok = httpClient.postData(g_deviceId, json, responseBody, configManager.getApiKey());
        wifiManager.loop();

        _lastHttpOk = ok;
        _blueBlinkUntil = millis() + 200;
        configManager.setServerReachable(ok);
        configManager.setServerStatus(httpClient.lastStatus(), httpClient.lastError());
        if (ok) {
            _publishFailCount = 0;
        } else if (_publishFailCount < 6) {
            _publishFailCount++;
            LOGF("[MAIN] Publish failed (%s) — retry in %lus\n",
                 httpClient.lastError().c_str(), retryInterval / 1000UL);
        }

        if (ok) {
            energyTracker.onSuccess();

            // The peaks buffered during the blackout have been delivered (the server merges
            // them into the gap rows), so they must not be resent on every later publish.
            if (_liveData.outage.hasData) {
                outageBuffer.clear();
                LOGD("[MAIN] Outage buffer delivered and cleared");
            }
            if (responseBody.length() > 0) {
                // One-shot data-reset handshake: execute exactly once when the server
                // sends resetData:true, then ack until the server clears the flag.
                bool resetCmd = configManager.isResetDataPending(responseBody);
                configManager.parseAndApply(responseBody);
                if (resetCmd) {
                    if (!_resetExecuted) {
                        _resetExecuted = true;
                        energyTracker.reset();
                        LOGF("[MAIN] *** Server-requested energy data reset executed ***\n");
                    }
                    _resetAckPending = true;
                } else {
                    _resetAckPending = false;
                }
            }

            // Finish provisioning without waiting for the next interval: once the key is
            // installed the server should see it immediately so it can confirm the state.
            if (configManager.consumeKeyUpdated()) {
                LOGF("[MAIN] Device key installed — publishing immediately to confirm\n");
                lastPublish = 0;
            }

            // This publish definitely reached the server, so the update outcome it carried
            // is now on record; drop it. (A failed publish keeps it for the retry.)
            if (otaUpdater.hasReport() && otaUpdater.reportStatus().length() > 0) {
                otaUpdater.clearReport();
                _clearStagedFirmwareReport();
            }

            // Last, because applying a command downloads + flashes (blocking) and then
            // reboots the board — nothing after it may assume the call returns.
            if (responseBody.length() > 0) _applyFirmwareCommand(responseBody);
        } else if (responseBody.length() > 0) {
            // A rejected publish (401/400/503) still carries serverTime. Discipline the
            // clock from it so a misconfigured device never shows 00:00 or a frozen time.
            configManager.syncClockOnly(responseBody);
        }
    }
}
