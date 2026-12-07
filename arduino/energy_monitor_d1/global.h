#ifndef GLOBAL_H
#define GLOBAL_H

#include <Arduino.h>
#include <WiFi.h>
#include <esp_system.h>
#include "log_manager.h"
#include "rtc_manager.h"


#define CURRENT_VERSION "9.23"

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
//  Target board
// ============================================================
// WeMos D1 mini ESP32 - ESP32-WROOM-32E, 4 MB flash, CP2104 USB-UART,
// USB-C, dual-core 240 MHz, PCB antenna.
//   build: esp32:esp32:d1_mini32 + PartitionScheme=min_spiffs
//          (two 1.9 MB OTA slots; the app is ~1.40 MB)
// Every pin used below is broken out on this board (outer + inner header rows),
// so the wiring of the previous board is preserved 1:1 except the RGB LED.
#define BOARD_NAME   "Wemos D1 mini ESP32"
#define HW_TAG       "d1mini32"
// Build marker. Each board now has its own OTA channel (see OTA_UPDATE_URL below), so the
// version may advance independently of the classic board. This tag makes the exact build
// visible in the boot banner and in /api/info, so "is the fixed firmware running?" is
// answerable without a flash tool.
#define BUILD_TAG    "d1-9.23-ctlrst"

// ============================================================
//  Pins
// ============================================================
// Same physical wiring as the previous board. The three RGB LED pins are the
// only ones that moved (old -> new):
//     red   12 -> 0      (GPIO0  = BOOT strap, see note below)
//     green 14 -> 4      (GPIO4  = the pin the old board used for ALARM_LED)
//     blue  13 -> 2      (GPIO2  = on-board LED, see note below)
#define PZEM1_RX    23   // Phase A 
#define PZEM1_TX    22   // Phase A 
#define PZEM2_RX    16   // Phase B 
#define PZEM2_TX    17   // Phase B 
#define PZEM3_RX    26   // Phase C 
#define PZEM3_TX    27   // Phase C 
// The old board had a separate overheat LED on GPIO4. GPIO4 is now the green
// channel of the RGB LED, so there is no dedicated pin left: -1 means "no pin",
// and the overheat state is shown by forcing the RGB LED solid red
// (see _alarmLed() / _rgbLoop() in energy_monitor.ino).
#define ALARM_LED   (-1)  // -1 = no dedicated LED, RGB red doubles as the alert
// RGB LED pins 
#define RGB_R       0    //  Red     (was 12)
#define RGB_G       4    //  Green   (was 14)
#define RGB_B       2    //  Blue    (was 13)
#define NTC_PIN     32   //  NTC 10K temperature sensor (ADC1_CH4)
#define DISPLAY_WAKE_PIN   25   //standby

// ------------------------------------------------------------
//  Boot-strapping note (hardware, not software)
// ------------------------------------------------------------
// GPIO0 and GPIO2 decide the boot mode. The RGB LED must therefore be wired
// common-anode (3V3 -> resistor -> LED -> GPIO): the pin is then pulled HIGH at
// reset, the LED stays dark, and the chip boots normally.
//   * common-cathode on GPIO0 would hold it LOW at reset -> the board would stop
//     in the serial bootloader and never run the firmware;
//   * common-cathode on GPIO2 would only add a faint glow at reset.
// If the module is common-cathode, move the red channel to a free pin instead:
// GPIO12 or GPIO13 are now unused (the old RGB pins) and are not strapping pins,
// so they can drive an LED safely. Do not use 34/35/36/39 - input only.
// GPIO2 also carries the on-board blue LED, so the blue channel makes that LED
// glow as well; harmless.

// ── Device identity ─────────────────────────────────────────────────────────
// This is the ONE place DEVICE_ID is defined. Do not define it anywhere else:
// before 9.11 it existed both here and in the sketch header, and the two values
// drifted apart silently (the .ino's copy won at compile time while the header's
// copy fed DEVICE_ID_DEFAULT).
//
// Factory default only: it is written to NVS on the first boot of a blank board,
// and rewritten only when g_saveDeviceId is true. Change it (e.g. "AYSAD-004")
// before flashing a new meter, otherwise two boards can enrol under the same
// device id and their histories would interleave.
#define DEVICE_ID "AYSAD-002"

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

// true  → display-only standby (eyes after the timeout; the ONLY way back is the
//         standby pin 25 going HIGH — a page refresh or an open browser tab must not
//         wake the panel, otherwise an open tab would hold the board in server mode
//         and publishing would stop for as long as the tab existed)
// false → standby disabled (display always on)
bool g_standbyEnabled = true;

// ---- Exclusive server / client mode ----------------------------------------
// One radio, one job. The board is either
//   SERVER: setup AP "Paishgar-Setup" (192.168.4.1) + full settings page ON, station OFF;
//   CLIENT: station link ON and publishing, AP + settings page OFF. The ONLY thing
//           exposed on the station IP is a read-only log page (GET / and /api/logs).
// Never both at once. With AP+STA together the AP netif competed with the station link
// for the default route: the meter stayed associated, the router still listed it, the
// page answered on 192.168.4.1 — and every TLS publish silently died. Removing the
// second interface removes the failure mode instead of trying to time around it. The
// client-mode log listener does not create an interface: it binds to the existing STA
// link, accepts GET only, and is stopped the moment the link drops.
//
// The switch is the standby pin (25): press it and the panel wakes into SERVER mode;
// after STANDBY_TIMEOUT_MS of no touch the panel sleeps and the board returns to
// CLIENT mode and publishes immediately. A board with no saved network is always in
// SERVER mode, because that AP is the only way to configure it.
//
// SERVER_WINDOW_MS bounds server mode even if the panel never sleeps (standby
// disabled, or a panel left awake): after this long without an HTTP request the board
// goes back to publishing on its own.
#define SERVER_WINDOW_MS  300000UL

// A publish blackout this long, with the station link UP and the board in client mode,
// means the TCP/TLS stack (or the heap) is wedged. The 2026-12-07 outage lasted 26
// minutes and ended only when the board was rebooted by hand: the local page answered,
// but not one publish completed. The loop then flushes the energy counter and the outage
// buffer to NVS and restarts on purpose. ESP.restart() does not cut the 5 V rail, so the
// PZEM registers keep their value across the reboot; with the flush this costs no energy.
// Only *transport* failures count - any HTTP answer (even 503) proves the stack works.
#define PUBLISH_BLACKOUT_RESTART_MS 900000UL   // 15 minutes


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




// ── OTA channel ─────────────────────────────────────────────────────────────
// One folder, one channel per board. The .NET Firmware page has a single upload area;
// the server classifies the image, stores it under this board's two fixed names and
// publishes this board's version marker. Nothing here depends on the uploaded file
// name, and this board never reads the classic board's files:
//
//   classic ESP32 : version.txt            + energy_monitor.ino.bin
//   this board    : version_d1.txt         + energy_monitor_d1.ino.bin
//
// Both update paths use those addresses:
//   * automatic (boot check + daily loop) -> OTA_VERSION_URL / OTA_FIRMWARE_FILENAME
//   * manual command from the panel       -> the url in the publish response
//
// The two board types are NOT interchangeable (this board's RGB is 0/4/2, ALARM_LED
// is -1), so the image itself is verified as well: every download and every local
// upload is scanned for HW_TAG and aborted if the tag is missing (see ota_updater.h).
// That check is the last line of defence, not the first: the server also refuses to
// queue a classic image for this board (HardwareTag = "d1mini32" in the payload).
const char* const OTA_UPDATE_SERVER        = "https://energy.aysad.ir";
const char* const OTA_UPDATE_URL           = "/firmware/energy_monitor/";
const char* const OTA_VERSION_URL          = "/firmware/energy_monitor/version_d1.txt";
const char* const OTA_FIRMWARE_FILENAME    = "energy_monitor_d1.ino.bin";
const unsigned long OTA_CHECK_INTERVAL_MS  = 86400000UL;  // 24 hours

// Largest image the local (device page) upload accepts. The app partition of this
// build is 1,966,080 bytes (PartitionScheme=min_spiffs); the current image is ~1.4 MB.
const size_t OTA_LOCAL_MAX_BYTES = 1966080UL;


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
    // One factor set per PHYSICAL phase, applied to the raw PZEM register before the
    // value is published. The server stores and bills the result, so the raw number is
    // never the recorded number. Defaults are neutral (1.0): an uncalibrated meter must
    // report exactly what the module measured, not a leftover factory multiplier.
    float voltage;
    float current;
    float power;
    float pf;
    float energy;
    float offset;   // additive amps, for a fixed clamp bias

    CalibrationFactors()
        : voltage(1.0f), current(1.0f), power(1.0f), pf(1.0f), energy(1.0f), offset(0.0f) {}
};

// [0]=phase A, [1]=phase B, [2]=phase C.
extern CalibrationFactors g_cal[3];
extern bool g_calEnabled;
// Revision of the factor set received from the server. 0 = never received one; it is
// echoed on every publish so the server can tell "applied" from "assumed".
extern int g_calRev;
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


