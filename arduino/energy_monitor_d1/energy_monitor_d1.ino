
// ════════════════════════════════════════════════════════════════════════════
//  IDENTITY — DEVICE_ID is defined in exactly ONE place: global.h
//
//  DEVICE_ID باید دقیقاً (حرف‌به‌حرف) با «شناسهٔ دستگاه» در سایت یکی باشد.
//  شمارهٔ دستگاه همان عدد انتهای شناسه است:  AYSAD-003  →  دستگاه شمارهٔ ۳
//
//  برای دستگاه بعدی:
//    ۱) در global.h مقدار DEVICE_ID را عوض کنید،
//    ۲) همان‌جا g_saveDeviceId را یک‌بار true کنید،
//    ۳) فلش کنید و بعد دوباره false کنید.
//
//  DEVICE_ID فقط یک‌بار در NVS نوشته می‌شود؛ تا وقتی g_saveDeviceId برابر false
//  است، مقدار ذخیره‌شده بر مقدار کامپایل‌شده اولویت دارد.
// ════════════════════════════════════════════════════════════════════════════


// شناسهٔ دستگاه در global.h تعریف شده و هنگام بوت در لاگ دستگاه چاپ می‌شود
// (`/api/logs`)؛ هنگام کامپایل با #pragma message نمایش داده نمی‌شود.

#include "global.h"
#include <Preferences.h>
#include "wifi_config_manager.h"
#include "http_client.h"
#include "phase_combiner.h"
#include "config_manager.h"
#include "outage_buffer.h"
#include "energy_tracker.h"
#include "ota_updater.h"
#include "temp_sensor.h"
#include "oled_display.h"
#include "esp_timer.h"
#include <freertos/FreeRTOS.h>
#include <freertos/queue.h>
#include <freertos/task.h>

WiFiConfigManager wifiManager;
HttpClient        httpClient;
PhaseCombiner     combiner;
ConfigManager     configManager;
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
bool              _lastHttpOk = false;
unsigned long     _lastTransportOkMs = 0;   // last time the server answered at all (see loop)
int               _publishFailCount = 0;    // drives the publish back-off while offline
unsigned long     _bootOtaAt = 0;           // deferred boot chores (see loop)
bool              _bootOtaDone = false;
unsigned long     _bootNtpAt = 0;
bool              _bootNtpDone = false;
unsigned long     _blueBlinkUntil = 0;
unsigned long     _lastTimeRetry = 0;      // last NTP fallback attempt while unsynced
bool              _resetExecuted = false;   // one-shot: don't re-run the server reset
bool              _resetAckPending = false; // keep acking until the server clears the flag

// ---- Async publish state ---------------------------------------------------
// The TLS exchange runs in its own task (core 0). The main loop only hands over a
// payload and later consumes the result, so the OLED, the RGB LED and the local page
// keep running while the board is talking to the server.
struct PublishRequest {
    String deviceId;
    String payload;
    String apiKey;
    uint32_t seq = 0;      // attempt id; see _publishSeq
};
struct PublishResult {
    bool   ok = false;
    int    status = 0;
    String body;
    String error;
    bool   tlsVerified = false;
    uint32_t seq = 0;      // echoes PublishRequest::seq
    unsigned long ms = 0;  // wall time of the whole attempt
};
static QueueHandle_t   _pubReqQ = nullptr;
static QueueHandle_t   _pubResQ = nullptr;
static volatile bool   _publishInFlight = false;
static unsigned long   _publishStartedMs = 0;
// Attempt id. The watchdog can give up on an attempt and let a new one start while the
// wedged one is still running; without an id its late result would clear the flag of the
// *new* attempt and the bookkeeping would drift. Only the result of the current attempt
// is allowed to change state.
static volatile uint32_t _publishSeq = 0;
static uint8_t         _publishStalls = 0;   // consecutive watchdog fires
// Per-boot random seed for the publish cadence (see the publish block in loop()). Every
// board is flashed from the same image, so without this a fleet powers up and publishes in
// lockstep: 500 meters at 15 s is a 500-request burst every 15 s instead of a smooth 33/s.
static uint32_t        _publishJitterSeed = 0;
// The result arrives asynchronously, by which time readOne() has already replaced
// _liveData and its outage block. Remember whether the payload that is actually in
// flight carried the buffered peaks, otherwise a delivered outage is never cleared.
static bool            _publishCarriedOutage = false;


String          g_persianTime      = "";
bool            g_debugDisabled    = false;
CalibrationFactors g_cal[3];            // one factor set per physical phase
bool              g_calEnabled = true;  // default: ON
int               g_calRev = 0;         // server factor-set revision this board applies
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

// The RGB LED is the board's only indicator. Alarm colours are driven exclusively by
// the counts the .NET server sends with each publish (see _rgbLoop); the meter never
// evaluates a rule of its own, so the LED can never disagree with the dashboard.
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

    // A publish is in flight: green/blue chase, and it outranks every alarm colour.
    // The operator asked for this explicitly: while the board is sending, the LED must
    // show "sending", not a disconnect/overheat blink that would look like a hang.
    if (_publishInFlight) {
        if (now - _rgbLastToggle > 150) { _rgbLastToggle = now; _rgbOn = !_rgbOn; }
        _rgbSet(_rgbOn ? 0 : 1, 1, _rgbOn ? 1 : 0);   // green <-> blue
        return;
    }

    // Alarm state is decided by the .NET server and mirrored here. The meter evaluates
    // nothing: it renders exactly the counts the last publish response carried.
    if (configManager.getServerAlarmCritical() > 0) {
        if (now - _rgbLastToggle > 300) { _rgbLastToggle = now; _rgbOn = !_rgbOn; }
        _rgbSet(_rgbOn ? 1 : 0, 0, 0);
        return;
    }

    
    if (configManager.getServerAlarmWarning() > 0) {
        if (now - _rgbLastToggle > 1000) { _rgbLastToggle = now; _rgbOn = !_rgbOn; }
        _rgbSet(_rgbOn ? 1 : 0, _rgbOn ? 1 : 0, 0);
        return;
    }

  
    
    // Server mode: the station link is deliberately off, so every "no link" colour
    // below would look like a fault. A slow white blink says "the setup page is open on
    // 192.168.4.1 and the meter is not sending on purpose".
    if (wifiManager.isServerMode()) {
        if (now - _rgbLastToggle > 700) { _rgbLastToggle = now; _rgbOn = !_rgbOn; }
        _rgbSet(_rgbOn ? 1 : 0, _rgbOn ? 1 : 0, _rgbOn ? 1 : 0);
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
    Serial.println("  Board: " BOARD_NAME " (" HW_TAG ")");
    Serial.println("  Build: " BUILD_TAG);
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

    // Radio power, sleep and auto-reconnect are all configured inside
    // wifiManager.begin()/the mode switches: setSleep() only works once WiFi.mode() has
    // initialised the driver, and auto-reconnect stays OFF because the manager owns the
    // retry ladder (rotate networks, hard-reset a wedged radio).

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

    // The publish task does the blocking DNS/TCP/TLS work on core 0, so the main loop
    // (display, RGB, PZEM reads, local page) never stalls while a publish is in flight.
    // Queues carry only pointers; the request/result structs own their Strings.
    _pubReqQ = xQueueCreate(2, sizeof(PublishRequest*));
    _pubResQ = xQueueCreate(2, sizeof(PublishResult*));

    // Random cadence offset for this boot. A fleet flashed from one image would otherwise
    // publish in lockstep; see the publish block in loop(). esp_random() is seeded from the
    // Wi-Fi/BT RF noise at boot, so two boards powered up together still differ.
    _publishJitterSeed = esp_random();

    if (_pubReqQ != nullptr && _pubResQ != nullptr) {
        // 16 KB: a TLS handshake with the CA bundle needs ~8-10 KB of stack, and the
        // payload/response Strings live here too. 12 KB left too little headroom.
        // Priority 1 matches loopTask, so neither starves the other.
        BaseType_t ok = xTaskCreatePinnedToCore(_publishTask, "publish", 16384, nullptr, 1, nullptr, 0);
        if (ok != pdPASS) {
            LOGD("[MAIN] ERROR: publish task could not be created");
            _pubReqQ = nullptr;   // publishing stays disabled rather than crashing
        }
    } else {
        LOGD("[MAIN] ERROR: publish queues could not be created");
    }

    wifiManager.begin();           // decides the start mode (see WiFiConfigManager::begin)
    wifiManager.setLiveDataRef(&_liveData);

    oledDisplay.setWifiStatus("Searching...", 0);
    LOGF("[MAIN] Scanning saved networks...\n");

    unsigned long wifiStart = millis();
    bool wifiConnected = false;
    int lastState = -1;
    String lastConnectingSsid = "";

    while (millis() - wifiStart < 20000) {
        wifiManager.loop();

        // Server mode means there is no station attempt to wait for: the setup AP is
        // already up (a board with no saved network, or one that was switched to server
        // mode at boot). Do not make the operator stare at "Searching..." for 20 s.
        if (wifiManager.isServerMode()) break;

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

        // The OTA probe and the NTP fallback both block for seconds (HTTP GET, SNTP
        // wait). Running them here made the meter unreachable and silent right after
        // boot — and a meter with no PZEM data looked permanently dead. They are now
        // deferred into loop(), after the board is already publishing.
        _bootOtaAt = millis() + 20000UL;
        _bootNtpAt = millis() + 45000UL;

        oledDisplay.setNormalMode();
    } else if (!wifiManager.hasSavedNetworks()) {
        // Nothing saved: begin() is already in server mode, so the setup AP is up and
        // that is the only way in.
        LOGF("[MAIN] No saved network — server mode, AP '%s' on 192.168.4.1\n", AP_SSID.c_str());
        oledDisplay.setWifiStatus("", 4);  // "No connection — AP ready on 192.168.4.1"
        delay(1500);
        oledDisplay.setNormalMode();
        _bootOtaAt = millis() + 20000UL;
        _bootNtpAt = millis() + 45000UL;
    } else {
        // A network is saved but did not answer within 20 s. The board stays in client
        // mode and keeps retrying (that is the whole point of the exclusive design:
        // no second interface to get in the way). The page is reachable after pressing
        // the standby pin, which wakes the panel and switches the board to server mode.
        LOGF("[MAIN] Saved network did not answer — staying in client mode and retrying\n");
        LOGF("[MAIN] Press the standby pin (GPIO%d) to open the setup AP\n", DISPLAY_WAKE_PIN);
        oledDisplay.setWifiStatus("", 5);  // "No link — wake panel for 192.168.4.1"
        // _loopWifi() returns to the slides on its own; the meter keeps retrying meanwhile.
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

// ------------------------------------------------------------
//  Async publish
// ------------------------------------------------------------
// The whole TLS exchange used to run inside loop(): DNS + TCP + handshake (up to 8 s),
// then the request/response window (up to 12 s). On this link a normal publish blocks
// for 1-2 s and a bad one for much longer, and while it blocks *nothing else runs* —
// the OLED stops animating, the RGB LED freezes on its last colour, the PZEM reads
// stop, and the board looks hung. That is exactly the reported symptom.
//
// The exchange now runs in its own task pinned to core 0 (the Wi-Fi core):
//   * the main loop hands over a ready-made payload and returns immediately;
//   * the task does the blocking DNS/TCP/TLS/HTTP work;
//   * the main loop picks the result up on its next pass and applies it.
// Nothing shared is touched by the task: the payload, the device id and the API key
// are copied into the request, and the response is copied back out of the result.
static void _publishTask(void* arg) {
    (void)arg;
    for (;;) {
        PublishRequest* req = nullptr;
        if (xQueueReceive(_pubReqQ, &req, portMAX_DELAY) != pdTRUE || req == nullptr) continue;

        auto* res = new PublishResult();
        const unsigned long t0 = millis();
        res->ok = httpClient.postData(req->deviceId, req->payload, res->body, req->apiKey);
        res->status = httpClient.lastStatus();
        res->error = httpClient.lastError();
        res->tlsVerified = httpClient.lastTlsVerified();
        res->seq = req->seq;
        res->ms = millis() - t0;
        delete req;

        if (xQueueSend(_pubResQ, &res, pdMS_TO_TICKS(5000)) != pdTRUE) {
            // Nobody consumed the result (should not happen: the main loop drains it
            // every pass). Free it rather than leak.
            delete res;
        }
    }
}

/// Hands a payload to the publish task. Returns false when the slot is busy.
static bool _enqueuePublish(const String& json) {
    if (_pubReqQ == nullptr || _publishInFlight) return false;
    auto* req = new PublishRequest();
    req->deviceId = g_deviceId;
    req->payload  = json;
    req->apiKey   = configManager.getApiKey();
    req->seq      = ++_publishSeq;
    _publishInFlight  = true;
    _publishStartedMs = millis();
    if (xQueueSend(_pubReqQ, &req, 0) != pdTRUE) {
        delete req;
        _publishInFlight = false;
        LOGD("[MAIN] Publish queue busy — payload dropped");
        return false;
    }
    return true;
}

/// Applies a finished publish on the main loop. Called once per loop() pass.
static void _handlePublishResult() {
    PublishResult* res = nullptr;
    if (xQueueReceive(_pubResQ, &res, 0) != pdTRUE || res == nullptr) {
        // Watchdog. Every blocking call in postData is bounded now (DNS + 12 s TCP + 15 s
        // TLS handshake + request write + 12 s response window), so a slot that is still
        // busy after 75 s means the publish task is genuinely wedged - not merely slow.
        //
        // Releasing the slot alone is not enough: the payload that was queued behind the
        // stuck attempt is stale by now, and the stuck attempt's late result would clear
        // the flag of whatever attempt is running at that moment. So: drop the queued
        // payload, bump the attempt id (making the old result ignorable), and after two
        // stalls in a row ask for a clean radio restart so the next attempt starts on a
        // fresh socket stack.
        if (_publishInFlight && millis() - _publishStartedMs > 75000UL) {
            PublishRequest* stale = nullptr;
            while (xQueueReceive(_pubReqQ, &stale, 0) == pdTRUE) { delete stale; stale = nullptr; }
            const unsigned long stuckMs = millis() - _publishStartedMs;
            _publishSeq++;
            _publishInFlight = false;
            _publishCarriedOutage = false;
            _lastHttpOk = false;
            LOGF("[MAIN] Publish watchdog: attempt stuck for %lums — slot released, queued payload dropped\n",
                 stuckMs);
            if (++_publishStalls >= 2) {
                _publishStalls = 0;
                LOGD("[MAIN] Two stuck publishes in a row — requesting a hard radio reset\n");
                wifiManager.requestRadioReset();
            }
        }
        return;
    }

    // Result of an attempt the watchdog already gave up on. Applying it would clear the
    // in-flight flag of the *current* attempt (and count a failure that is not one).
    if (res->seq != _publishSeq) {
        LOGF("[MAIN] Ignoring stale publish result (attempt %u, current %u, %lums)\n",
             (unsigned)res->seq, (unsigned)_publishSeq, res->ms);
        delete res;
        return;
    }

    _publishInFlight = false;

    // A single attempt that took this long means the link/socket was in a bad state even
    // though it eventually answered. Rebuild the radio before the next publish so the
    // following attempt does not inherit the same wedged TCP/TLS state.
    if (res->ms > 30000UL) {
        LOGF("[MAIN] Publish attempt took %lums — requesting a hard radio reset\n", res->ms);
        wifiManager.requestRadioReset();
    } else {
        _publishStalls = 0;
    }

    const bool carriedOutage = _publishCarriedOutage;
    _publishCarriedOutage = false;

    const bool ok = res->ok;
    const int  status = res->status;
    const String errText = res->error;
    String& responseBody = res->body;

    // Any HTTP status - even 503 - proves the TCP/TLS stack completed an exchange. Only
    // a run of *transport* failures (status <= 0: no connect, no response) can mean the
    // stack is wedged; the controlled-restart block in loop() watches this timestamp so
    // a busy or erroring server never triggers a reboot.
    if (status > 0) _lastTransportOkMs = millis();

    _lastHttpOk = ok;
    _blueBlinkUntil = millis() + 200;
    configManager.setServerReachable(ok);
    configManager.setServerStatus(status, errText);
    if (ok) {
        _publishFailCount = 0;
    } else if (_publishFailCount < 6) {
        _publishFailCount++;
        LOGF("[MAIN] Publish failed (%s) — wifi=%d dBm heap=%u\n",
             errText.c_str(), WiFi.RSSI(), ESP.getFreeHeap());
    }

    if (ok) {
        energyTracker.onSuccess();

        // The peaks buffered during the blackout have been delivered (the server merges
        // them into the gap rows), so they must not be resent on every later publish.
        if (carriedOutage) {
            outageBuffer.clear();
            LOGD("[MAIN] Outage buffer delivered and cleared");
        }

        if (responseBody.length() > 0) {
            // One-shot data-reset handshake: execute exactly once when the server
            // sends resetData:true, then ack until the server clears the flag.
            bool resetCmd = configManager.isResetDataPending(responseBody);
            configManager.parseAndApply(responseBody);

            // Server-side "clear alarms": wipe the local history exactly once, then echo
            // the applied epoch on the next publish. This is what makes a clear on the
            // server also clear the meter, including after an offline period.
            if (configManager.hasPendingAlarmClear()) {
                configManager.confirmAlarmClear();
            }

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

    delete res;
}

void loop() {
    // Apply a finished publish before anything else: the task on core 0 may have
    // completed while the display was being drawn, and the outcome drives the LED,
    // the clock, the reset ack and the OTA handshake.
    _handlePublishResult();

    _rgbLoop();
    wifiManager.loop();
    // OTA needs the station link: in server mode there is no route, and a blocking
    // HTTP GET would freeze the local page for the whole connect timeout.
    if (wifiManager.isClientMode()) otaUpdater.loop();

    unsigned long now = millis();

    // The panel is NOT woken by page activity any more. Only the standby pin brings it
    // back (see the mode block below): a browser tab left open would otherwise keep the
    // display awake, hold the board in server mode and stop publishing for as long as
    // the tab existed.
    wifiManager.consumeUiActivity();   // drained so the flag cannot go stale

    // Standby must never cost the network link. The driver can fall back to its default
    // modem sleep after a reconnect, so re-assert full power periodically instead of
    // trusting the one call made at boot. Auto-reconnect stays off on purpose: our own
    // retry ladder rotates networks and hard-resets a wedged radio, which the driver's
    // "retry the same AP forever" would prevent.
    if (now - _lastRadioGuard >= 10000) {
        _lastRadioGuard = now;
        WiFi.setSleep(false);
    }

    // ---- Exclusive server / client mode -----------------------------------
    // One radio, one job, never both:
    //   * panel awake  -> SERVER: setup AP "Paishgar-Setup" + full settings page ON, station OFF;
    //   * panel asleep -> CLIENT: station ON and publishing, AP + settings page OFF
    //                     (only the read-only log page answers on the station IP).
    //
    // The ONLY switch is the standby pin. A page refresh, an open browser tab, the UI
    // polling or an alarm must never change the mode: an open tab would otherwise hold
    // the board in server mode and publishing would stop for as long as the tab existed.
    // (That was the reported failure: data flowed for a few minutes, the panel was
    // woken, and from then on nothing reached the server although the router still
    // listed the board. AP+STA together let the AP netif steal the default route.)
    {
        static unsigned long _serverSince = 0;

        const bool pinHigh = digitalRead(DISPLAY_WAKE_PIN) == HIGH;

        // Level, not edge: while the button is held the panel must stay awake and the
        // board must stay in server mode. requestServerMode() only sets an intent, so
        // calling it every pass is free; applyNetMode() switches on a real change only.
        // Waking here (instead of in a second block further down) keeps the two rules
        // from fighting: a held button can no longer fall into standby, ask for client
        // mode and kill the page under the operator's hand.
        if (pinHigh) {
            wifiManager.requestServerMode();
            oledDisplay.wake();          // no-op unless the panel is in standby
        }

        // Only a real sleep ends the server session - and never while the button is held.
        if (oledDisplay.isStandby() && !pinHigh) wifiManager.requestClientMode();

        // No saved network: the setup AP is the only way in, so server mode is forced.
        if (!wifiManager.hasSavedNetworks()) wifiManager.requestServerMode();

        // A board with standby disabled has no sleep event to end the server session, so
        // bound it by inactivity instead: after SERVER_WINDOW_MS without a single HTTP
        // request the meter goes back to publishing on its own.
        if (wifiManager.isServerMode()) {
            if (_serverSince == 0) _serverSince = now;
            const unsigned long lastActivity =
                wifiManager.lastHttpRequestMs() > _serverSince ? wifiManager.lastHttpRequestMs()
                                                               : _serverSince;
            if (!g_standbyEnabled && !pinHigh && (now - lastActivity) > SERVER_WINDOW_MS) {
                LOGD("[MAIN] Server window expired - back to client mode\n");
                wifiManager.requestClientMode();
                _serverSince = 0;
            }
        } else {
            _serverSince = 0;
        }

        // A mode switch restarts the radio. Never do that under a publish that is in
        // flight: the TLS exchange would die mid-handshake and the task would have to
        // unwind a dead socket. The switch happens a few seconds later instead.
        if (!_publishInFlight) wifiManager.applyNetMode();

        // A fresh client session publishes at once instead of waiting out the old
        // interval: the link was just rebuilt and the server should see the meter
        // immediately (this is also what makes the mode switch feel instant).
        const bool clientNow = wifiManager.isClientMode();
        static bool _wasClient = false;
        if (clientNow && !_wasClient) {
            lastPublish = 0;
            LOGD("[MAIN] Client mode: publishing resumes now\n");
        }
        _wasClient = clientNow;
    }

    // ---- Controlled restart after a long transport blackout -----------------
    // The 2026-12-07 outage lasted 26 minutes and ended only when the board was rebooted
    // by hand: the station link was up and the local page answered, but not one publish
    // completed. A TCP/TLS stack (or a heap) in that state cannot be repaired from inside
    // the process, so reboot on purpose. Only transport failures count: any HTTP answer,
    // even 503, refreshes _lastTransportOkMs in _handlePublishResult, so a busy or
    // erroring server never triggers this.
    //
    // The restart costs no energy. energyTracker.flush() and outageBuffer.flush() write
    // the current state to NVS first, and ESP.restart() does not cut the 5 V rail, so the
    // PZEM registers keep counting across it - this is strictly safer than a power cut.
    {
        static bool _linkWasUp = false;
        const bool linkUp = wifiManager.isClientMode() && WiFi.status() == WL_CONNECTED;

        if (!linkUp) {
            _linkWasUp = false;
        } else if (!_linkWasUp) {
            // Start the clock when the link (re)appears, so a long Wi-Fi outage is not
            // mistaken for a wedged stack and does not cause an immediate reboot.
            _linkWasUp = true;
            _lastTransportOkMs = now;
        } else if (!_publishInFlight &&
                   now - _lastTransportOkMs >= PUBLISH_BLACKOUT_RESTART_MS) {
            LOGF("[MAIN] No server response for %lums with the link up - controlled restart\n",
                 now - _lastTransportOkMs);
            energyTracker.flush();
            outageBuffer.flush();
            delay(200);
            ESP.restart();
        }
    }

    // Outcome of an operator-initiated connect (POST /api/connect). By the time it is
    // known the setup AP is already off, so the OLED reports it instead of the browser.
    {
        bool ok = false;
        String ssid, detail;
        if (wifiManager.consumeConnectResult(ok, ssid, detail)) {
            oledDisplay.showNotice(ok ? "Wi-Fi OK" : "Wi-Fi FAILED", ssid, detail,
                                   ok ? 5000 : 8000);
        }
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

    // The standby pin is handled once, in the exclusive-mode block above: it is the
    // only thing that wakes the panel and the only thing that selects server mode.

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
        // A server-mode session counts too: the meter is not publishing on purpose, so
        // those windows are exactly as invisible to the server as a network outage.
        if (combiner.takeWindowCompleted() &&
            (!configManager.isServerReachable() || !wifiManager.isClientMode())) {
            outageBuffer.addWindow(_liveData);
            outageBuffer.save();
        }

     
        // No local alarm evaluation: the .NET server owns every rule (over/under
        // voltage, current, power, PF, frequency, imbalance, phase loss, temperature).
        // The LED is painted from the counts it sends back, so there is exactly one
        // engine and the board can never invent an alarm of its own.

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

    
    // The station link only exists in client mode. In server mode the AP and the local
    // page own the radio and publishing is deliberately paused: the last known server
    // state is left untouched so the page does not report a fault that is not one, and
    // the windows that pass meanwhile are buffered below (see the outage condition).
    if (!wifiManager.isClientMode()) {
        return;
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

    // Bench / unwired board: no PZEM answers, so every publish is a heartbeat. The normal
    // 15 s cadence then spends a full TLS handshake every 15 s and starves the device's own
    // web page (the loop is single-threaded, and the measured handshake on this link is
    // 1.1-2.2 s for a 1.3 KB body). A 30 s heartbeat keeps the meter "online" for the
    // panel, keeps the "last update" counter from looking frozen, and still leaves the
    // loop free. As soon as one phase answers, the configured interval is used again.
    const bool anyPhaseNow = _liveData.phaseA.connected || _liveData.phaseB.connected ||
                             _liveData.phaseC.connected;
    if (!anyPhaseNow && interval < 30000UL) interval = 30000UL;

    // Fleet jitter. Every meter is flashed from the same image, so without this they boot
    // and retry in lockstep: 500 devices on a 15 s cadence become a 500-request burst every
    // 15 s instead of a smooth ~33/s, and after an outage the whole fleet reconnects in the
    // same second. The offset is fixed per boot (up to a fifth of the interval) so this
    // device's cadence stays stable, and each retry gets a small extra random delay so a
    // fleet that went offline together does not come back together.
    const unsigned long cadenceJitter = _publishJitterSeed % (interval / 5 + 1);
    const unsigned long period = interval + cadenceJitter;

    unsigned long nextDue = period;
    if (!_lastHttpOk) {
        // 3 s, 6 s, 12 s, 24 s, then the normal interval. Without this a dead
        // endpoint was retried every 3 s; each TLS handshake costs heap and blocks
        // the loop, which made the whole device feel frozen.
        int shift = _publishFailCount > 3 ? 3 : _publishFailCount;
        unsigned long backoff = 3000UL << shift;
        if (backoff < period) {
            backoff += esp_random() % 1500UL;   // de-synchronise the fleet's retries
            if (backoff > period) backoff = period;
        }
        nextDue = backoff < period ? backoff : period;
    }
    if (!_publishInFlight && now - lastPublish >= nextDue) {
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
        // Calibration revision this publish really reflects. The server compares it with
        // the revision it wants and pushes the set only when they differ; seeing the new
        // number come back is the proof that the factors are live, not just stored.
        _liveData.calRev = g_calRev;
        // Alarm rule revision and applied clear epoch. Both are echoed so the server can
        // stop re-pushing rules and can prove that a server-side clear reached this meter.
        _liveData.alarmRev = configManager.getAlarmRevision();
        _liveData.alarmClearRev = configManager.getAlarmClearRevision();
        // A clear pressed on the local page rides the next publish until the server
        // confirms it; the flag is persisted in NVS, so an outage cannot lose it.
        _liveData.alarmClearRequest = configManager.hasPendingAlarmClearRequest();

        // Key enrolment/recovery identity. The MAC is sent on EVERY publish, even while the
        // clock is still unknown and the TLS channel is therefore unvalidated.
        //
        // Withholding it until the clock was trusted created a deadlock: the clock is set
        // from the server's reply, the reply only arrives if the publish is accepted, and a
        // meter whose key was lost/rotated is only re-keyed when the server can match its
        // MAC. So a board that booted with an unknown clock could never be recovered — it
        // just kept sending keyless publishes that were denied.
        //
        // A MAC is not a secret: it is broadcast in every 802.11 frame on the same network.
        // Sending it over an unvalidated TLS socket reveals nothing an eavesdropper does
        // not already have, and the key itself is still withheld until the channel is
        // validated (see http_client.h).
        _liveData.deviceMac = getDeviceMac();

        // readOne() replaces the whole struct every second, so identity/OTA fields are
        // (re)filled here, immediately before serialising: the running image's version
        // plus any update outcome that still has to reach the server.
        _liveData.firmwareVersion = OTAUpdater::currentVersion();
        _stageFirmwareReport();

        // Outage peaks buffered while the link was down ride along with the catch-up
        // publish. The server merges them into the rows it writes for the gap and confirms
        // with outageAccepted, after which the buffer is cleared.
        if (outageBuffer.hasPending()) outageBuffer.populate(_liveData.outage);
        _publishCarriedOutage = _liveData.outage.hasData;

        String json = _liveData.toJson();

        const bool anySensor = _liveData.phaseA.connected || _liveData.phaseB.connected ||
                               _liveData.phaseC.connected;
        if (!anySensor) {
            // Explicit heartbeat line: the board is alive and talking to the server even
            // though no PZEM answered. This is a valid state, not a failure. RSSI is logged
            // here because "publish failed" and "Wi-Fi is marginal" look identical from the
            // panel; the number makes the difference visible.
            LOGF("[MAIN] Heartbeat (no PZEM data) up=%lus temp=%.1fC wifi=%d dBm heap=%u\n",
                 millis() / 1000, _liveData.temperature, WiFi.RSSI(), ESP.getFreeHeap());
        }

        // Hand the payload to the publish task and return to the main loop immediately.
        // Everything below this point runs later, in _handlePublishResult().
        _enqueuePublish(json);
    }
}
