#ifndef GLOBAL_H
#define GLOBAL_H

#include <Arduino.h>
#include <WiFi.h>
#include <esp_system.h>
#include "log_manager.h"
#include "rtc_manager.h"


#define CURRENT_VERSION "9.11"

// ============================================================
//  Reset diagnostics (RTC-retained, survive panic/WDT resets)
// ============================================================
// The USB serial console is taken over by PZEM3 (UART0 remapped to GPIO26/27), so a
// panic message is never visible on the PC. These values live in RTC memory across a
// reset, letting the web UI report WHY the previous run ended and how long it lasted.
extern uint32_t g_diagBootCount;      // how many times this board has booted since power-on
extern uint32_t g_diagResetReason;    // esp_reset_reason() of the current run
extern uint32_t g_diagLastUptimeS;    // uptime of the previous run (updated every 5 s)
extern uint32_t g_diagMinHeap;        // lowest free heap seen in the previous run

inline const char* resetReasonName(uint32_t r) {
    switch (r) {
        case ESP_RST_POWERON:   return "POWERON";
        case ESP_RST_EXT:       return "EXT_PIN";
        case ESP_RST_SW:        return "SOFTWARE";
        case ESP_RST_PANIC:     return "PANIC(crash)";
        case ESP_RST_INT_WDT:   return "INT_WDT(interrupt blocked)";
        case ESP_RST_TASK_WDT:  return "TASK_WDT(task stuck)";
        case ESP_RST_WDT:       return "OTHER_WDT";
        case ESP_RST_DEEPSLEEP: return "DEEPSLEEP";
        case ESP_RST_BROWNOUT:  return "BROWNOUT(power)";
        case ESP_RST_SDIO:      return "SDIO";
        default:                return "UNKNOWN";
    }
}

// ============================================================
//  Pins
// ============================================================
#define PZEM1_RX    23   // Phase A 
#define PZEM1_TX    22   // Phase A 
#define PZEM2_RX    16   // Phase B 
#define PZEM2_TX    17   // Phase B 
#define PZEM3_RX    26   // Phase C 
#define PZEM3_TX    27   // Phase C 
#define ALARM_LED    4   // Temperature alert 
// RGB LED pins 
#define RGB_R       12   //  Red   
#define RGB_G       14   //  Green 
#define RGB_B       13   //  Blue  
#define NTC_PIN     32   //  NTC 10K temperature sensor (ADC1_CH4)
#define DISPLAY_WAKE_PIN   25   //standby

// The sketch header (energy_monitor.ino) defines DEVICE_ID so the device number
// is visible the moment the file is opened. This fallback keeps the headers
// self-contained if they are ever included from somewhere else.
#ifndef DEVICE_ID
#define DEVICE_ID "AYSAD-003"
#endif

const String  DEVICE_ID_DEFAULT  = DEVICE_ID;
bool          g_saveDeviceId     = false;  // true → write DEVICE_ID_DEFAULT 

// const String  API_BASE_URL       = "http://192.168.1.125:5204";
const String  API_BASE_URL       = "https://energy.aysad.ir";

const String  API_ENDPOINT       = "/api/ingestion/publish";

const String  SITE_URL           = "errorservice.ir";


#define GMT_OFFSET_SEC    12600    
#define DAYLIGHT_OFFSET_SEC 0


const unsigned long PUBLISH_INTERVAL_MS = 15000;
const unsigned long WINDOW_MS          = 15000;   


const String  AP_SSID            = "Paishgar-Setup";
const String  AP_PASSWORD        = "2537025370";  

// ============================================================
//  Temperature source
// ============================================================
// true  → read the external 10 kΩ NTC on NTC_PIN (GPIO 32)
// false → read the ESP32 internal temperature sensor
bool g_useExternalTemp = true;

// ---------------------------------------------------------------------------
//  NTC model (10 kΩ @ 25 °C, B25/85 = 3950) and runtime calibration
// ---------------------------------------------------------------------------
// The numbers below describe the sensor and the divider, not the board. They live
// here (not in temp_sensor.h) so both the sensor and the config manager can use
// them: the device page derives a one-point correction from the same equation.
#define NTC_R_FIXED          10000.0f   // series resistor, ohms
#define NTC_R25              10000.0f   // NTC resistance at 25 °C
#define NTC_BETA             3950.0f    // B25/85; check the sensor datasheet
#define NTC_T0_K             298.15f    // 25 °C in kelvin
#define NTC_VREF_V           3.30f      // divider supply
#define NTC_DEFAULT_GAIN     1.0f       // fixed: no resistance correction, offset only
#define NTC_DEFAULT_OFFSET_C 0.0f       // NVS default: no additive trim
// Hardware fact for this board, not a setting: the NTC is the element between the ADC
// node and 3V3 (the fixed 10 kΩ goes to GND). Warming the sensor therefore RAISES the
// node voltage. Change this one define only if a different divider is fitted.
#define NTC_SENSOR_TO_VCC    1          // 0 = NTC to GND, 1 = NTC to 3V3

// A systematic divider error (wrong series resistor, sensor that is not exactly
// 10 kΩ, 3V3 rail tolerance) scales the measured resistance by a constant, which
// shifts the whole curve. resGain is that constant's inverse; offsetC is a final
// additive trim. ConfigManager owns the values (NVS + device page); TempSensor
// only reads them. revision tells the sensor to drop its EWMA history so a new
// calibration is visible on the very next sample instead of blending with the old.
struct NtcCalibration {
    float    resGain  = NTC_DEFAULT_GAIN;
    float    offsetC  = NTC_DEFAULT_OFFSET_C;
    bool     toVcc    = (NTC_SENSOR_TO_VCC != 0);
    uint32_t revision = 1;
};
NtcCalibration g_ntcCal;

// Diagnostics shown on the device page (updated by TempSensor on every sample).
uint32_t g_ntcLastMv  = 0;
float    g_ntcLastOhm = 0.0f;   // raw resistance before resGain
float    g_ntcLastC   = 0.0f;   // last filtered temperature
bool     g_ntcValid   = false;  // last conversion was physically plausible

// The ESP32 internal sensor measures CPU die temp, NOT ambient.
// It is inaccurate (±10 °C or more) and varies per chip — correct
// it with a fixed offset: actual = sensor reading + this offset.
// Example: sensor reads 45 °C when the room is 26 °C → offset = -19.
// (No effect when g_useExternalTemp = true)
#define ESP_INTERNAL_TEMP_OFFSET -19.0f

// ============================================================
//  Display / standby
// ============================================================
#define DISPLAY_REFRESH_MS 100  // OLED refresh cadence in main loop (ms)
#define STANDBY_TIMEOUT_MS 180000UL  // 3 min of slides → standby

// true  → display-only standby (eyes after the timeout; waking is via pin 25 HIGH or
//         by opening/refreshing the web dashboard. Wi-Fi, the HTTP server and publish
//         keep running the whole time)
// false → standby disabled (display always on)
bool g_standbyEnabled = true;


const int     MAX_SAVED_NETWORKS = 3;
const int     MAX_FAILS          = 3;    
const int     MAX_ALARMS         = 20;   
const int     MAX_HTTP_RESPONSE  = 2048;  
const float   PZEM_ENERGY_MAX    = 4294967.0f;  
const float   MAX_ENERGY_DELTA   = 0.5f;        

// Device API keys are sent verbatim in an HTTP header ("X-Api-Key: <key>"). A key
// containing CR, LF, NUL or any other non-printable byte could terminate the header
// block early and inject extra request lines, so only printable ASCII without
// spaces is accepted. Server-generated keys are 43-char base64url, but operators may
// paste a shared secret, hence the wider 16..200 length window.
inline bool isValidApiKeyString(const String& v) {
    if (v.length() < 16 || v.length() > 200) return false;
    for (size_t i = 0; i < v.length(); i++) {
        const char c = v[i];
        if (c < 0x21 || c > 0x7E) return false;
    }
    return true;
}




const char* const OTA_UPDATE_SERVER        = "https://energy.aysad.ir";
const char* const OTA_UPDATE_URL           = "/firmware/energy_monitor/";
const char* const OTA_VERSION_URL          = "/firmware/energy_monitor/version.txt";
const char* const OTA_FIRMWARE_FILENAME    = "energy_monitor.ino.bin";
const unsigned long OTA_CHECK_INTERVAL_MS  = 86400000UL;  // 24 hours


extern String          g_persianTime;         


inline bool isTimeSynced() {
    return rtcManager.isOk();
}

inline time_t getCurrentTime() {
    return rtcManager.getEpoch();
}

inline String getTimestamp() {
    return rtcManager.getTimestamp();
}


extern bool g_debugDisabled;

#define LOGD(msg)       do { logManager.add(msg); if (!g_debugDisabled) { Serial.println(msg); } } while(0)
#define LOGD_T(msg)     do { if (!g_debugDisabled) { Serial.print(msg); } } while(0)
#define LOGF(fmt, ...)  do { char _lb[LOG_LINE_MAX]; snprintf(_lb, sizeof(_lb), fmt, ##__VA_ARGS__); logManager.add(_lb); if (!g_debugDisabled) { Serial.print(_lb); } } while(0)


enum SensorType : uint8_t {
    SENSOR_CLAMP = 0,
    SENSOR_RING = 1
};


struct CalibrationFactors {
    float current;
    float power;
    float pf;
    float energy;
    float offset;
    CalibrationFactors() : current(2.05f), power(2.10f), pf(1.02f), energy(2.10f), offset(0.0f) {}
};

extern CalibrationFactors g_cal;
extern bool g_calEnabled;
extern SensorType g_sensorType;


String g_deviceId;  

void saveDeviceIdToNvs(const String& id);
String loadDeviceIdFromNvs();

// Hardware MAC of the Wi-Fi interface, used once for zero-touch key enrolment.
// Normalised as uppercase colon-separated hex; empty if the radio is not ready.
static inline String getDeviceMac() {
    uint8_t mac[6] = {0, 0, 0, 0, 0, 0};
    WiFi.macAddress(mac);
    char buf[18];
    snprintf(buf, sizeof(buf), "%02X:%02X:%02X:%02X:%02X:%02X",
             mac[0], mac[1], mac[2], mac[3], mac[4], mac[5]);
    if (mac[0] == 0 && mac[1] == 0 && mac[2] == 0 &&
        mac[3] == 0 && mac[4] == 0 && mac[5] == 0) return String();
    return String(buf);
}

// Any epoch before this is "clock never set" (2023-11-14). TLS chain validation
// and any secret in transit require a clock we can trust.
#define MIN_VALID_EPOCH 1700000000UL

#endif


