#ifndef ENERGY_TRACKER_H
#define ENERGY_TRACKER_H

#include <Arduino.h>
#include <Preferences.h>
#include <math.h>
#include "global.h"

// ---------------------------------------------------------------------------
//  EnergyTracker — monotonic cumulative energy counter
//
//  The PZEM-004T exposes a 32-bit Wh register. That register is *cumulative*:
//  it only grows while the phase is powered, and it survives ESP32 reboots.
//  This tracker converts the raw register into a stable, monotonically
//  increasing, calibrated "published" counter plus a per-publish delta:
//
//    raw register (PZEM)  --increment-->  published counter (sent as "energy")
//                                       \-> pending delta (sent as "delta")
//
//  Why not publish the raw register directly?
//    * energy calibration must scale consumption, and scaling a cumulative
//      value retroactively would make the counter jump whenever the factor
//      changes; here the factor is applied only to new increments.
//    * a meter reset / module swap (counter drops to 0) must not make the
//      published counter go backwards (the server would treat that as "no
//      consumption" until the old value is exceeded).
//
//  The server treats "energy" as authoritative and recomputes consumption
//  from consecutive values, so retries of the same payload cannot double
//  count. "delta" is kept for older servers only.
//
//  NVS is written at most every NVS_SAVE_INTERVAL_MS (or every
//  NVS_SAVE_ENERGY_KWH of consumption) to spare the flash. This is safe:
//  after a reboot the missing increment is reconstructed from the raw PZEM
//  register, which keeps counting while the ESP32 is off.
// ---------------------------------------------------------------------------

#define NVS_SAVE_INTERVAL_MS   900000UL   // 15 minutes
#define NVS_SAVE_ENERGY_KWH    5.0        // ...or sooner after this much energy

class EnergyTracker {
public:
    void begin() {
        Preferences p;
        p.begin("energy", true);
        for (int i = 0; i < 3; i++) {
            _pub[i]  = p.getDouble(("c" + String(i)).c_str(), 0);   // published (calibrated) counter
            _raw[i]  = p.getDouble(("r" + String(i)).c_str(), -1);  // last raw PZEM register (-1 = unknown)
            _init[i] = p.getBool(("f" + String(i)).c_str(), false);
            _d0[i]   = p.getDouble(("d0" + String(i)).c_str(), 0);
            _m0[i]   = p.getDouble(("m0" + String(i)).c_str(), 0);
            _y0[i]   = p.getDouble(("y0" + String(i)).c_str(), 0);
            _pkA[i]  = p.getFloat(("pA" + String(i)).c_str(), 0);
            _pkW[i]  = p.getFloat(("pW" + String(i)).c_str(), 0);
        }
        _lastDay    = p.getInt("lD", 0);
        _lastMonth  = p.getInt("lM", 0);
        _lastYear   = p.getInt("lY", 0);
        _nvsWearCnt = p.getULong("wear", 0);
        p.end();

        _lastSave = millis();
        LOGF("[TRACKER] loaded from NVS (wear count: %lu)\n", _nvsWearCnt);
        _checkNvsWear();
    }

    /// Feed one raw PZEM reading. Only call with a reading that was actually
    /// obtained from the meter (connected == true); cached/stale values must
    /// not be fed, otherwise a reconnect jump would look like consumption.
    /// Returns true if the reading was accepted.
    bool update(int phase, double val, bool connected = true) {
        if (phase < 0 || phase > 2) return false;
        if (!connected) return false;
        if (isnan(val) || isinf(val) || val < 0 || val >= PZEM_ENERGY_MAX)
            return false;

        // First ever valid reading for this phase -> adopt it as the baseline.
        if (!_init[phase])
            return _adopt(phase, val, keepPublished: false);

        // Published/raw baseline was cleared (web reset) or is unknown (firmware
        // upgraded from the old delta-based tracker). Adopt the meter value.
        if (_raw[phase] < 0)
            return _adopt(phase, val, keepPublished: true);

        const double prevRaw = _raw[phase];

        if (val < prevRaw) {
            const double drop = prevRaw - val;
            if (drop > prevRaw * 0.5 && drop > 1.0) {
                // Genuine meter reset / module swap (CRC-valid frame with a much
                // smaller value). Keep the published counter where it is and
                // restart counting from the new raw register.
                LOGF("[TRACKER] Phase %c: meter reset (drop=%.3f kWh), rebasing raw baseline\n",
                     'A' + phase, drop);
                _raw[phase] = val;
                _dirtyRaw[phase] = true;
                _save();
                return true;
            }
            // Small backwards tick = PZEM measurement noise; ignore.
            return false;
        }

        const double rawDelta = val - prevRaw;

        // A real counter appeared after an unknown/zero baseline (phase came back
        // after a long outage, meter replaced, or first reading was 0). Adopt the
        // absolute value without counting the jump as consumption.
        if (prevRaw <= 0.0005 && rawDelta > MAX_ENERGY_DELTA) {
            LOGF("[TRACKER] Phase %c: counter appeared at %.3f kWh, adopting without delta\n",
                 'A' + phase, val);
            _raw[phase] = val;
            _dirtyRaw[phase] = true;
            const double adopted = _calEnergy(val);
            if (adopted > _pub[phase]) _pub[phase] = adopted;
            if (_d0[phase] <= 0) _d0[phase] = _pub[phase];
            if (_m0[phase] <= 0) _m0[phase] = _pub[phase];
            if (_y0[phase] <= 0) _y0[phase] = _pub[phase];
            _dirtyPub[phase] = _dirtyD0[phase] = _dirtyM0[phase] = _dirtyY0[phase] = true;
            _rolloverCheck();
            _save();
            return true;
        }

        _raw[phase] = val;
        _dirtyRaw[phase] = true;

        if (rawDelta > 0) {
            const double inc = _calEnergy(rawDelta);
            _pub[phase]     += inc;
            _pending[phase] += inc;
            _unsavedKWh     += inc;
            _dirtyPub[phase] = true;
        }

        _rolloverCheck();

        if (_unsavedKWh >= NVS_SAVE_ENERGY_KWH ||
            millis() - _lastSave >= NVS_SAVE_INTERVAL_MS)
            _save();

        return true;
    }

    /// Cumulative published energy for a phase (what gets sent as "energy").
    double energy(int phase) const {
        if (phase < 0 || phase > 2) return 0;
        return _pub[phase] < 0 ? 0 : _pub[phase];
    }

    /// Consumption since the last successful publish (legacy "delta" field).
    /// Deliberately NOT capped: after a long outage this can be several kWh,
    /// and the server needs it to recover the real consumption.
    double delta(int phase) const {
        if (phase < 0 || phase > 2) return 0;
        return _pending[phase] < 0 ? 0 : _pending[phase];
    }

    /// Called after the server accepted a payload. The cumulative counter is
    /// authoritative, so only the legacy pending delta is cleared here.
    void onSuccess() {
        for (int i = 0; i < 3; i++) _pending[i] = 0;
        if (millis() - _lastSave >= NVS_SAVE_INTERVAL_MS) _save();
    }

    void updatePeaks(int phase, float current, float power) {
        if (phase < 0 || phase > 2) return;
        bool chg = false;
        if (current > _pkA[phase]) { _pkA[phase] = current; chg = true; _dirtyPkA[phase] = true; }
        if (power   > _pkW[phase]) { _pkW[phase] = power;   chg = true; _dirtyPkW[phase] = true; }
        if (chg && millis() - _lastSave >= NVS_SAVE_INTERVAL_MS) _save();
    }

    float peakCurrent(int phase) const {
        return (phase >= 0 && phase < 3) ? _pkA[phase] : 0;
    }

    float peakPower(int phase) const {
        return (phase >= 0 && phase < 3) ? _pkW[phase] : 0;
    }

    /// Reset the *published* counter and the daily/monthly/yearly baselines.
    /// The next reading re-adopts the meter's absolute value (so the server
    /// never sees the counter jump backwards) and starts counting from there.
    void reset() {
        for (int i = 0; i < 3; i++) {
            _pub[i]  = -1;   // re-adopt on next reading
            _raw[i]  = -1;   // raw baseline unknown
            _init[i] = true; // do NOT seed _pub from the lifetime counter again
            _pending[i] = 0;
            _d0[i] = 0; _m0[i] = 0; _y0[i] = 0;
            _pkA[i] = 0; _pkW[i] = 0;
            _dirtyPub[i] = _dirtyRaw[i] = _dirtyInit[i] = true;
            _dirtyD0[i] = _dirtyM0[i] = _dirtyY0[i] = true;
            _dirtyPkA[i] = _dirtyPkW[i] = true;
        }
        _lastDay = 0; _lastMonth = 0; _lastYear = 0;
        _dirtyDay = _dirtyMonth = _dirtyYear = true;
        _unsavedKWh = 0;
        _save();
        LOGD("[TRACKER] reset");
    }

    // full JSON for captive-portal dashboard
    String toJson() const {
        String j = "{";
        for (int i = 0; i < 3; i++) {
            if (i > 0) j += ",";
            j += "\"" + String(char('a' + i)) + "\":{";
            j += "\"c\":"  + String(energy(i), 3);
            j += ",\"d\":"  + String(_period(energy(i), _d0[i]), 3);
            j += ",\"m\":"  + String(_period(energy(i), _m0[i]), 3);
            j += ",\"y\":"  + String(_period(energy(i), _y0[i]), 3);
            j += ",\"pkA\":" + String(_pkA[i], 2);
            j += ",\"pkW\":" + String(_pkW[i], 0);
            j += "}";
        }
        j += "}";
        return j;
    }

    bool hasValidTime() const { return getCurrentTime() >= 100000; }

private:
    double _pub[3]  = {0, 0, 0};      // published (calibrated) cumulative counter
    double _raw[3]  = {-1, -1, -1};   // last raw PZEM register (-1 = unknown)
    double _pending[3] = {0, 0, 0};   // consumption since last successful publish
    bool   _init[3] = {false, false, false};
    double _d0[3]   = {0, 0, 0};
    double _m0[3]   = {0, 0, 0};
    double _y0[3]   = {0, 0, 0};
    float  _pkA[3]  = {0, 0, 0};
    float  _pkW[3]  = {0, 0, 0};
    int    _lastDay   = 0;
    int    _lastMonth = 0;
    int    _lastYear  = 0;
    unsigned long _lastSave = 0;
    double _unsavedKWh = 0;

    // Per-key dirty flags (NVS wear reduction)
    bool _dirtyPub[3]   = {false, false, false};
    bool _dirtyRaw[3]   = {false, false, false};
    bool _dirtyInit[3]  = {false, false, false};
    bool _dirtyD0[3]    = {false, false, false};
    bool _dirtyM0[3]    = {false, false, false};
    bool _dirtyY0[3]    = {false, false, false};
    bool _dirtyPkA[3]   = {false, false, false};
    bool _dirtyPkW[3]   = {false, false, false};
    bool _dirtyDay      = false;
    bool _dirtyMonth    = false;
    bool _dirtyYear     = false;
    unsigned long _nvsWearCnt = 0;
    unsigned long _nvsFailCnt = 0;
    unsigned long _lastWarn = 0;

    /// Apply the voltage-independent energy calibration factor to an increment.
    /// The factor is loaded from the server config; defend against garbage.
    static double _calEnergy(double v) {
        if (!g_calEnabled) return v;
        const float f = g_cal.energy;
        if (isnan(f) || isinf(f) || f <= 0 || f > 10.0f) return v;
        return v * f;
    }

    bool _adopt(int phase, double val, bool keepPublished) {
        _raw[phase]  = val;
        _init[phase] = true;
        _dirtyRaw[phase] = _dirtyInit[phase] = true;

        // Seed the published counter from the meter when there is nothing usable
        // to keep. This is the "first boot / NVS wiped" path: the published
        // value must be on the same scale as what the server already stored
        // (calibrated lifetime), otherwise the counter would move backwards by
        // the whole lifetime. A >plausibility forward jump is rejected by the
        // server and only rebases its baseline, so this cannot create a spike.
        if (!keepPublished || _pub[phase] <= 0.0005) {
            _pub[phase] = _calEnergy(val);
            _d0[phase]  = _pub[phase];
            _m0[phase]  = _pub[phase];
            _y0[phase]  = _pub[phase];
            _dirtyPub[phase] = _dirtyD0[phase] = _dirtyM0[phase] = _dirtyY0[phase] = true;
        }

        LOGF("[TRACKER] Phase %c: adopted raw=%.3f kWh, published=%.3f kWh\n",
             'A' + phase, val, _pub[phase]);
        _rolloverCheck();
        _save();
        return true;
    }

    static double _period(double cur, double start) {
        double v = cur - start;
        return (v < 0) ? 0 : v;
    }

    void _rolloverCheck() {
        time_t now = getCurrentTime();
        if (now < 100000) return;
        struct tm* t = localtime(&now);
        if (!t) return;
        int d = t->tm_mday;
        int m = t->tm_mon + 1;
        int y = t->tm_year + 1900;

        bool changed = false;

        if (d != _lastDay) {
            for (int i = 0; i < 3; i++) {
                _d0[i] = _pub[i];
                _pkA[i] = 0;
                _pkW[i] = 0;
                _dirtyD0[i] = _dirtyPkA[i] = _dirtyPkW[i] = true;
            }
            _lastDay = d;
            _dirtyDay = true;
            changed = true;
        }

        if (m != _lastMonth) {
            for (int i = 0; i < 3; i++) {
                _m0[i] = _pub[i];
                _dirtyM0[i] = true;
            }
            _lastMonth = m;
            _dirtyMonth = true;
            changed = true;
        }

        if (y != _lastYear) {
            for (int i = 0; i < 3; i++) {
                _y0[i] = _pub[i];
                _dirtyY0[i] = true;
            }
            _lastYear = y;
            _dirtyYear = true;
            changed = true;
        }

        if (changed) _save();
    }

    void _save() {
        Preferences p;
        p.begin("energy", false);
        bool wrote = false;
        // Preferences returns false on write failure (nvs_set_* / nvs_commit fail,
        // e.g. partition full). Failed writes keep the dirty flag and are retried
        // on the next _save(), so a stale baseline is never silently accepted.
        for (int i = 0; i < 3; i++) {
            if (_dirtyPub[i])  { if (p.putDouble(("c" + String(i)).c_str(),  _pub[i]))  { _dirtyPub[i]  = false; wrote = true; } else _nvsFailCnt++; }
            if (_dirtyRaw[i])  { if (p.putDouble(("r" + String(i)).c_str(),  _raw[i]))  { _dirtyRaw[i]  = false; wrote = true; } else _nvsFailCnt++; }
            if (_dirtyInit[i]) { if (p.putBool(("f" + String(i)).c_str(),   _init[i])) { _dirtyInit[i] = false; wrote = true; } else _nvsFailCnt++; }
            if (_dirtyD0[i])   { if (p.putDouble(("d0" + String(i)).c_str(), _d0[i]))   { _dirtyD0[i]   = false; wrote = true; } else _nvsFailCnt++; }
            if (_dirtyM0[i])   { if (p.putDouble(("m0" + String(i)).c_str(), _m0[i]))   { _dirtyM0[i]   = false; wrote = true; } else _nvsFailCnt++; }
            if (_dirtyY0[i])   { if (p.putDouble(("y0" + String(i)).c_str(), _y0[i]))   { _dirtyY0[i]   = false; wrote = true; } else _nvsFailCnt++; }
            if (_dirtyPkA[i])  { if (p.putFloat(("pA" + String(i)).c_str(),  _pkA[i]))  { _dirtyPkA[i]  = false; wrote = true; } else _nvsFailCnt++; }
            if (_dirtyPkW[i])  { if (p.putFloat(("pW" + String(i)).c_str(),  _pkW[i]))  { _dirtyPkW[i]  = false; wrote = true; } else _nvsFailCnt++; }
        }
        if (_dirtyDay)   { if (p.putInt("lD", _lastDay))   { _dirtyDay   = false; wrote = true; } else _nvsFailCnt++; }
        if (_dirtyMonth) { if (p.putInt("lM", _lastMonth)) { _dirtyMonth = false; wrote = true; } else _nvsFailCnt++; }
        if (_dirtyYear)  { if (p.putInt("lY", _lastYear))  { _dirtyYear  = false; wrote = true; } else _nvsFailCnt++; }
        if (wrote) {
            _nvsWearCnt++;
            if (p.putULong("wear", _nvsWearCnt)) _checkNvsWear();
        }
        p.end();
        _lastSave = millis();
        _unsavedKWh = 0;
        if (_nvsFailCnt > 0 && millis() - _lastWarn > 60000) {
            _lastWarn = millis();
            LOGF("[TRACKER] *** NVS write failures: %lu total (retrying) ***\n", _nvsFailCnt);
        }
    }

    void _checkNvsWear() {
        if (_nvsWearCnt == 1000 || _nvsWearCnt == 5000 || _nvsWearCnt == 10000 ||
            _nvsWearCnt == 50000 || _nvsWearCnt == 100000 ||
            (_nvsWearCnt > 0 && _nvsWearCnt % 50000 == 0)) {
            LOGF("[TRACKER] *** NVS wear: %lu writes ***\n", _nvsWearCnt);
        }
    }
};

#endif
