#ifndef TEMP_SENSOR_H
#define TEMP_SENSOR_H

#include <Arduino.h>
#include "global.h"

// ---------------------------------------------------------------------------
//  Temperature: 10 kΩ NTC on NTC_PIN (GPIO 32 = ADC1_CH4)
// ---------------------------------------------------------------------------
// Default wiring (g_ntcCal.toVcc = false):
//
//     3V3 ──[ R_FIXED 10k ]──┬── ADC (GPIO32)
//                            └──[ NTC 10k ]── GND
//
// so the node voltage FALLS as the NTC heats up. If the module is the other way
// round (NTC to 3V3, fixed resistor to GND), tick "NTC to 3V3" on the device page
// (g_ntcCal.toVcc = true); otherwise the curve is mirrored and a 35 °C room reads
// as 15 °C.
//
// Accuracy comes from four things (the order matters):
//   * the eFuse-calibrated ADC reading (analogReadMilliVolts, not raw counts);
//   * a trimmed mean of 32 samples (drop the 8 lowest and 8 highest) so a single
//     noisy conversion or a nearby Wi-Fi burst cannot move the result;
//   * the Beta equation with the sensor's own R25 and B — the same model every
//     NTC library uses, evaluated in place so there is no dependency to drift;
//   * a runtime one-point calibration (g_ntcCal) that corrects the divider error.
//     This is the part that actually fixes a reading that is several degrees off:
//     a 10 kΩ sensor whose divider behaves like 12 kΩ reads ~21 °C in a 26.5 °C
//     room, and no equation can know that. The device page measures the real
//     temperature, turns it into a resistance ratio and stores it in NVS.
#define NTC_ADC_SAMPLES      32         // conversions per reading
#define NTC_MEDIAN_TRIM      8          // samples dropped from each end
#define NTC_RAIL_MARGIN_MV   40.0f      // closer than this to 0/3V3 = open or short
#define NTC_EWMA_ALPHA       0.30f      // smoothing (1.0 = no filter)
#define NTC_MIN_C            (-20.0f)
#define NTC_MAX_C            125.0f
#define NTC_INVALID_C        (-127.0f)  // "no sensor" marker; consumers treat < -50 as none
#define NTC_FAIL_HOLD_READS  12         // 12 x 5 s = 60 s of faults before giving up

#define TEMP_SAMPLES         3          // samples for the internal fallback
#define TEMP_MIN             (-40)
#define TEMP_MAX             85

class TempSensor {
public:
    void begin() {
        if (!g_useExternalTemp) {
            // ESP32 internal sensor (CPU die temperature), used only when asked.
            LOGF("[TEMP] Source: ESP32 internal temperature sensor\n");
            return;
        }

        analogSetAttenuation(ADC_11db);   // full 0–3.3 V range
        pinMode(NTC_PIN, INPUT);

        _appliedRevision = g_ntcCal.revision;
        uint32_t mv = _readMilliVolts();
        float c = NAN;
        bool ok = _convert(mv, c);
        _lastValid = ok ? c : NAN;
        _ok = ok;
        g_ntcLastC = ok ? c : NTC_INVALID_C;

        LOGF("[TEMP] Source: NTC 10K on GPIO %d (R25=%.0f, B=%.0f, Rfixed=%.0f, NTC_to_%s, gain=%.4f, offset=%+.2f) -> %s\n",
             NTC_PIN, NTC_R25, NTC_BETA, NTC_R_FIXED,
             g_ntcCal.toVcc ? "3V3" : "GND", g_ntcCal.resGain, g_ntcCal.offsetC,
             ok ? "reading" : "NO VALID READING (check wiring)");
        if (ok) LOGF("[TEMP] First reading: %.2f C (%lu mV, %.0f ohm)\n",
                     c, (unsigned long)mv, g_ntcLastOhm);
        else    LOGF("[TEMP] First sample: %lu mV is outside the divider range\n", (unsigned long)mv);
    }

    float read() {
        if (!g_useExternalTemp) return _readInternal();

        // A calibration saved from the device page applies to the next sample. The
        // old EWMA value belongs to the old calibration, so drop it; otherwise the
        // corrected value would fade in over several samples.
        if (g_ntcCal.revision != _appliedRevision) {
            _appliedRevision = g_ntcCal.revision;
            _lastValid = NAN;
            _failStreak = 0;
            LOGF("[TEMP] Calibration applied: gain=%.4f offset=%+.2f NTC_to_%s\n",
                 g_ntcCal.resGain, g_ntcCal.offsetC, g_ntcCal.toVcc ? "3V3" : "GND");
        }

        uint32_t mv = _readMilliVolts();
        float c = NAN;
        if (_convert(mv, c)) {
            _failStreak = 0;
            _ok = true;
            if (isnan(_lastValid)) _lastValid = c;                 // first good sample
            else _lastValid += NTC_EWMA_ALPHA * (c - _lastValid);  // smooth noise
            g_ntcLastC = _lastValid;
            return _lastValid;
        }

        _ok = false;
        if (_failStreak < 255) _failStreak++;

        // A brief glitch (RF burst, ADC hiccup) is bridged with the last value; a
        // sensor that stayed invalid for a minute is reported as "no sensor" so the
        // panel does not show a comfortable 25 °C next to a dead probe.
        if (_failStreak < NTC_FAIL_HOLD_READS && !isnan(_lastValid)) {
            g_ntcLastC = _lastValid;
            return _lastValid;
        }
        if (_failStreak == NTC_FAIL_HOLD_READS)
            LOGF("[TEMP] NTC fault: %lu mV is outside the divider range for %d reads; reporting no-sensor\n",
                 (unsigned long)mv, _failStreak);
        g_ntcLastC = NTC_INVALID_C;
        return NTC_INVALID_C;
    }

    /// Last conversion produced a physically plausible value.
    bool isValid() const { return _ok; }

private:
    float _lastValid = NAN;
    uint8_t _failStreak = 0;
    bool _ok = false;
    uint32_t _appliedRevision = 0;

    /// Median-ish: 32 calibrated conversions, sorted, then the middle 16 averaged.
    uint32_t _readMilliVolts() {
        uint32_t s[NTC_ADC_SAMPLES];
        for (int i = 0; i < NTC_ADC_SAMPLES; i++) s[i] = analogReadMilliVolts(NTC_PIN);

        // Insertion sort: 32 items, five seconds apart — no measurable cost.
        for (int i = 1; i < NTC_ADC_SAMPLES; i++) {
            uint32_t v = s[i];
            int j = i - 1;
            while (j >= 0 && s[j] > v) { s[j + 1] = s[j]; j--; }
            s[j + 1] = v;
        }

        uint32_t sum = 0;
        const int keep = NTC_ADC_SAMPLES - 2 * NTC_MEDIAN_TRIM;
        for (int i = NTC_MEDIAN_TRIM; i < NTC_ADC_SAMPLES - NTC_MEDIAN_TRIM; i++) sum += s[i];
        return sum / keep;
    }

    /// mV -> °C. Returns false for an open/short divider or an implausible result,
    /// so a disconnected probe can never be mistaken for a real temperature.
    bool _convert(uint32_t mv, float& outC) {
        g_ntcLastMv = mv;
        g_ntcValid = false;

        const float v = mv / 1000.0f;
        const float vs = NTC_VREF_V;
        const float margin = NTC_RAIL_MARGIN_MV / 1000.0f;

        if (!isfinite(v) || v <= margin || v >= vs - margin) return false;

        // Topology decides which side of the divider the NTC sits on. With R_FIXED
        // equal to R25 the two are mirrored around 25 °C, so the wrong choice is
        // invisible near room temperature and obvious at 35 °C (it reads 15 °C).
        float rRaw;
        if (g_ntcCal.toVcc) rRaw = NTC_R_FIXED * (vs - v) / v;
        else                rRaw = NTC_R_FIXED * v / (vs - v);
        if (!isfinite(rRaw) || rRaw <= 0.0f) return false;
        g_ntcLastOhm = rRaw;

        // One-point calibration. The gain is the ratio between the resistance the
        // sensor should have had and the resistance the divider actually produced.
        float gain = g_ntcCal.resGain;
        if (!isfinite(gain) || gain < 0.2f || gain > 5.0f) gain = 1.0f;
        const float r = rRaw * gain;
        if (r < 50.0f || r > 5.0e6f) return false;

        float offsetC = g_ntcCal.offsetC;
        if (!isfinite(offsetC) || offsetC < -20.0f || offsetC > 20.0f) offsetC = 0.0f;

        const float invT = 1.0f / NTC_T0_K + logf(r / NTC_R25) / NTC_BETA;
        if (!(invT > 0.0f)) return false;

        const float c = 1.0f / invT - 273.15f + offsetC;
        if (!isfinite(c) || c < NTC_MIN_C || c > NTC_MAX_C) return false;

        outC = c;
        g_ntcValid = true;
        return true;
    }

    /// ESP32 die temperature, only when g_useExternalTemp is false.
    float _readInternal() {
        float sum = 0;
        int valid = 0;
        for (int i = 0; i < TEMP_SAMPLES; i++) {
            float t = temperatureRead() + ESP_INTERNAL_TEMP_OFFSET;
            if (t > TEMP_MIN && t < TEMP_MAX) { sum += t; valid++; }
            delay(5);
        }
        if (valid > 0) {
            _lastValid = sum / valid;
            g_ntcLastC = _lastValid;
            g_ntcValid = true;
        }
        if (isnan(_lastValid)) {
            g_ntcValid = false;
            return 0;
        }
        return _lastValid;
    }
};

#endif
