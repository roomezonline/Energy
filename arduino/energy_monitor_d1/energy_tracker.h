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
//  NVS_SAVE_ENERGY_KWH of consumption) to spare the flash.
//
//  It used to be 15 minutes, on the assumption that the missing increment
//  could be reconstructed from the raw PZEM register because that register
//  "keeps counting while the ESP32 is off". That assumption is WRONG on this
//  board: the PZEM modules are powered from the same 5 V rail as the ESP32,
//  so a power cut clears their Wh registers too. After a cold boot the meter
//  reads ~0, the stored state is up to 15 minutes old, and the published
//  counter silently jumped backwards (0.035 -> 0.001 kWh was observed). The
//  server keeps a monotonic running sum of deltas, so it kept the energy the
//  device forgot and the two totals diverged.
//
//  Two defences now:
//    * save every 2 minutes, so at most ~2 minutes of energy can be lost, and
//    * never let the published counter move backwards on a meter reset.
// ---------------------------------------------------------------------------

#define NVS_SAVE_INTERVAL_MS   120000UL   // 2 minutes
#define NVS_SAVE_ENERGY_KWH    0.05       // ...or sooner after this much energy
#define NVS_RETRY_MS           15000UL    // retry a failed write after 15 s

class EnergyTracker {
public:
    void begin() {
        Preferences p;
        p.begin("energy", true);

        // The whole counter state lives in one NVS blob so a power loss can never leave the
        // raw baseline and the published counter from two different saves. Writing them as
        // separate keys (the old layout) meant a crash between "publish += x" and
        // "raw = new" made the next boot count x a second time — a silent double bill.
        _PersistState st;
        size_t got = p.getBytes("state", &st, sizeof(st));
        bool loaded = got == sizeof(st) && st.magic == PERSIST_MAGIC &&
                      st.version == 1 && st.bytes == (uint16_t)sizeof(st) && _sane(st);

        if (loaded) {
            _loadFrom(st);
            LOGD("[TRACKER] loaded atomic state from NVS");
        } else {
            _loadLegacy(p);
            LOGD("[TRACKER] loaded legacy NVS keys (will be migrated on the next save)");
        }

        _nvsWearCnt = loaded ? st.wear : p.getULong("wear", 0);
        p.end();

        _lastSave = millis();
        LOGF("[TRACKER] loaded from NVS (wear count: %lu)\n", _nvsWearCnt);
        _checkNvsWear();

        // Persist immediately after a legacy load: from now on the atomic blob is the only
        // source of truth, and it survives the next unexpected reboot intact.
        //
        // IMPORTANT: only migrate when the legacy keys actually carry state. Writing an
        // all-zero blob after a *failed read* used to destroy a perfectly good counter,
        // which is exactly how "today" jumped back to zero after a reboot.
        if (!loaded) {
            bool legacyHasState = false;
            for (int i = 0; i < 3; i++)
                if (_init[i] || _pub[i] > 0.0005) legacyHasState = true;
            if (legacyHasState) _save();
        }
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
            return _adopt(phase, val, false);

        // Published/raw baseline was cleared (web reset) or is unknown (firmware
        // upgraded from the old delta-based tracker). Adopt the meter value.
        if (_raw[phase] < 0)
            return _adopt(phase, val, true);

        const double prevRaw = _raw[phase];

        if (val < prevRaw) {
            const double drop = prevRaw - val;

            // A PZEM whose supply was cut restarts its Wh register at zero, so the
            // first reading after a cold boot is ~0 while the stored baseline is
            // whatever it was. A genuine meter reset / module swap also lands at
            // ~0. Measurement noise, by contrast, is a one- or two-Wh tick right
            // next to the old value. Separate the two: a reset only rebases the
            // raw baseline, it must NEVER drag the published counter backwards,
            // because that counter is the lifetime total the server already
            // stored (a backwards step there is what made the device's total
            // disagree with the dashboard).
            const bool nearZero = (val <= 0.005 && prevRaw > 0.005);
            if (nearZero || drop > 0.05) {
                LOGF("[TRACKER] Phase %c: meter reset (raw %.3f -> %.3f kWh, -%.3f); "
                     "keeping published %.3f kWh so the counter never moves backwards\n",
                     'A' + phase, prevRaw, val, drop, _pub[phase]);
                _raw[phase] = val;
                _dirtyRaw[phase] = true;
                _save();   // persist the new baseline before anything else can fail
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
            const double adopted = _calEnergy(phase, val);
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
            const double inc = _calEnergy(phase, rawDelta);
            _pub[phase]     += inc;
            _pending[phase] += inc;
            _unsavedKWh     += inc;
            _dirtyPub[phase] = true;
        }

        _rolloverCheck();

        if (_unsavedKWh >= NVS_SAVE_ENERGY_KWH ||
            millis() - _lastSave >= NVS_SAVE_INTERVAL_MS ||
            (_saveRetry && (long)(millis() - _retryAt) >= 0))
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

    /// Force the counter state to NVS now. Used before a controlled restart: a software
    /// reboot does not cut the 5 V rail (so the PZEM register survives), and flushing
    /// here means the restart costs exactly zero energy instead of up to 2 minutes.
    void flush() { _save(); }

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
    /// The lifetime display restarts at zero, exactly like the server's data, and the raw
    /// PZEM register is kept so the next reading adds only consumption that happens after
    /// the reset. Re-adopting the meter's absolute value here (the old behaviour) is why a
    /// server-side reset still left a non-zero "lifetime" on the device page.
    void reset() {
        for (int i = 0; i < 3; i++) {
            _pub[i]  = 0;
            _pending[i] = 0;
            _d0[i] = 0; _m0[i] = 0; _y0[i] = 0;
            _pkA[i] = 0; _pkW[i] = 0;
            _dirtyPub[i] = _dirtyD0[i] = _dirtyM0[i] = _dirtyY0[i] = true;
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
    bool          _saveRetry = false;   // last _save() failed; retry soon
    unsigned long _retryAt = 0;
    unsigned long _retryDelay = NVS_RETRY_MS;  // doubles per failure, capped at 2 min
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

    // ---- Atomic persisted state ------------------------------------------------
    static const uint32_t PERSIST_MAGIC = 0x45545231UL;  // 'ETR1'

    struct _PersistState {
        uint32_t magic;
        uint16_t version;
        uint16_t bytes;
        double   pub[3];
        double   raw[3];
        double   d0[3];
        double   m0[3];
        double   y0[3];
        float    pkA[3];
        float    pkW[3];
        uint8_t  init[3];
        uint8_t  pad[5];
        int32_t  lastDay;
        int32_t  lastMonth;
        int32_t  lastYear;
        uint32_t wear;
    };

    static bool _finite(double v) { return !isnan(v) && !isinf(v); }

    /// Rejects a blob that is structurally valid but numerically impossible: a random or
    /// half-written NVS page must not become a counter baseline.
    static bool _sane(const _PersistState& st) {
        for (int i = 0; i < 3; i++) {
            if (!_finite(st.pub[i]) || st.pub[i] < -1.0 || st.pub[i] > 1.0e7) return false;
            if (!_finite(st.raw[i]) || st.raw[i] < -1.0 || st.raw[i] > 1.0e8) return false;
            if (!_finite(st.d0[i])  || st.d0[i]  < -1.0 || st.d0[i]  > 1.0e7) return false;
            if (!_finite(st.m0[i])  || st.m0[i]  < -1.0 || st.m0[i]  > 1.0e7) return false;
            if (!_finite(st.y0[i])  || st.y0[i]  < -1.0 || st.y0[i]  > 1.0e7) return false;
            if (!_finite(st.pkA[i]) || st.pkA[i] < 0) return false;
            if (!_finite(st.pkW[i]) || st.pkW[i] < 0) return false;
        }
        return true;
    }

    void _fill(_PersistState& st) const {
        st = _PersistState();
        for (int i = 0; i < 3; i++) {
            st.pub[i] = _pub[i];
            st.raw[i] = _raw[i];
            st.d0[i]  = _d0[i];
            st.m0[i]  = _m0[i];
            st.y0[i]  = _y0[i];
            st.pkA[i] = _pkA[i];
            st.pkW[i] = _pkW[i];
            st.init[i] = _init[i] ? 1 : 0;
        }
        st.lastDay = _lastDay;
        st.lastMonth = _lastMonth;
        st.lastYear = _lastYear;
    }

    void _loadFrom(const _PersistState& st) {
        for (int i = 0; i < 3; i++) {
            _pub[i]  = st.pub[i];
            _raw[i]  = st.raw[i];
            _d0[i]   = st.d0[i];
            _m0[i]   = st.m0[i];
            _y0[i]   = st.y0[i];
            _pkA[i]  = st.pkA[i];
            _pkW[i]  = st.pkW[i];
            _init[i] = st.init[i] != 0;
        }
        _lastDay = st.lastDay;
        _lastMonth = st.lastMonth;
        _lastYear = st.lastYear;
    }

    /// One-time migration from the pre-2026 key layout (c0/r0/f0/...).
    void _loadLegacy(Preferences& p) {
        for (int i = 0; i < 3; i++) {
            _pub[i]  = p.getDouble(("c" + String(i)).c_str(), 0);
            _raw[i]  = p.getDouble(("r" + String(i)).c_str(), -1);
            _init[i] = p.getBool(("f" + String(i)).c_str(), false);
            _d0[i]   = p.getDouble(("d0" + String(i)).c_str(), 0);
            _m0[i]   = p.getDouble(("m0" + String(i)).c_str(), 0);
            _y0[i]   = p.getDouble(("y0" + String(i)).c_str(), 0);
            _pkA[i]  = p.getFloat(("pA" + String(i)).c_str(), 0);
            _pkW[i]  = p.getFloat(("pW" + String(i)).c_str(), 0);
        }
        _lastDay   = p.getInt("lD", 0);
        _lastMonth = p.getInt("lM", 0);
        _lastYear  = p.getInt("lY", 0);
    }

    void _clearDirty() {
        for (int i = 0; i < 3; i++) {
            _dirtyPub[i] = _dirtyRaw[i] = _dirtyInit[i] = false;
            _dirtyD0[i] = _dirtyM0[i] = _dirtyY0[i] = false;
            _dirtyPkA[i] = _dirtyPkW[i] = false;
        }
        _dirtyDay = _dirtyMonth = _dirtyYear = false;
    }

    /// Apply the voltage-independent energy calibration factor of ONE phase to an
    /// increment. The factor is set from the server panel (or the local page); defend
    /// against garbage so a bad factor can never explode or zero out billing.
    static double _calEnergy(int phase, double v) {
        if (!g_calEnabled) return v;
        if (phase < 0 || phase > 2) return v;
        const float f = g_cal[phase].energy;
        if (isnan(f) || isinf(f) || f < 0.1f || f > 10.0f) return v;
        return v * f;
    }

    bool _adopt(int phase, double val, bool keepPublished) {
        _raw[phase]  = val;
        _init[phase] = true;
        _dirtyRaw[phase] = _dirtyInit[phase] = true;

        // Seed the published counter from the meter ONLY on the first ever reading, when
        // there is nothing to keep. This is the "first boot / NVS wiped" path: the value
        // must be on the same scale as what the server already stored. After a server-side
        // energy reset the counter must start at zero instead — the reset clears _pub and
        // keeps _raw, so the next reading adds only new consumption.
        if (!keepPublished) {
            _pub[phase] = _calEnergy(phase, val);
            _d0[phase]  = _pub[phase];
            _m0[phase]  = _pub[phase];
            _y0[phase]  = _pub[phase];
            _dirtyPub[phase] = _dirtyD0[phase] = _dirtyM0[phase] = _dirtyY0[phase] = true;
        } else if (_pub[phase] < 0) {
            // Firmware older than 9.15 stored -1 as the "cleared" sentinel. Never publish
            // a negative lifetime: start this phase at zero and grow from here.
            _pub[phase] = 0;
            _dirtyPub[phase] = true;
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
            // Never treat the very first valid clock (lastDay == 0) as a new day:
            // after a reboot the clock is unknown until the first publish, and the
            // old code zeroed today/month/year at that moment.
            if (_lastDay != 0) {
                for (int i = 0; i < 3; i++) {
                    _d0[i] = _pub[i];
                    _pkA[i] = 0;
                    _pkW[i] = 0;
                    _dirtyD0[i] = _dirtyPkA[i] = _dirtyPkW[i] = true;
                }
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
        _PersistState st;
        _fill(st);
        st.magic = PERSIST_MAGIC;
        st.version = 1;
        st.bytes = (uint16_t)sizeof(st);
        st.wear = (uint32_t)_nvsWearCnt;

        Preferences p;
        p.begin("energy", false);
        // One key, one atomic NVS write: either the whole state (raw + published + period
        // baselines) is stored, or none of it is. Failed writes retry on the next _save().
        size_t wrote = p.putBytes("state", &st, sizeof(st));
        if (wrote != sizeof(st)) {
            // One immediate retry: a single transient NVS error must not cost two
            // minutes of energy (or, worse, leave the state unsaved across a reboot).
            wrote = p.putBytes("state", &st, sizeof(st));
        }
        if (wrote == sizeof(st)) {
            if (_nvsFailCnt > 0) {
                LOGF("[TRACKER] NVS write recovered after %lu failed attempt(s)\n", _nvsFailCnt);
                _nvsFailCnt = 0;
            }
            _saveRetry = false;
            _retryDelay = NVS_RETRY_MS;
            _nvsWearCnt++;
            p.putULong("wear", _nvsWearCnt);
            _clearDirty();
            _unsavedKWh = 0;
            _checkNvsWear();
        } else {
            // A failed write never touches the live counters: _pub/_raw/_pending live in
            // RAM and stay correct. It only means the last good blob is still on flash, so
            // a power loss rolls the persisted state back by the un-saved interval. Both
            // halves of the state (raw + published) are in the same blob, so they always
            // roll back together - the server therefore sees a backwards jump, which
            // EnergyDeltaEngine.CumulativeDelta answers with 0 (never a fake spike).
            // Retry soon, but back off if the failure persists: a transient error is fixed
            // within 15 s, while a permanently broken/full NVS settles at the normal
            // 2-minute budget instead of hammering the flash every 15 s (the 9.10 lesson:
            // write storms are what kill the NVS, not the energy counter itself).
            _nvsFailCnt++;
            _saveRetry = true;
            unsigned long wait = _retryDelay;
            _retryAt = millis() + wait;
            _retryDelay = (wait * 2 > NVS_SAVE_INTERVAL_MS) ? NVS_SAVE_INTERVAL_MS : wait * 2;
            if (millis() - _lastWarn > 60000) {
                _lastWarn = millis();
                LOGF("[TRACKER] *** NVS write failed (%lu consecutive) - retrying in %lus ***\n",
                     _nvsFailCnt, (unsigned long)(wait / 1000));
            }
        }
        p.end();

        _lastSave = millis();
        if (!_saveRetry) _unsavedKWh = 0;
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
