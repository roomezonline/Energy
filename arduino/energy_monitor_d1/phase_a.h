#ifndef PHASE_A_H
#define PHASE_A_H

#include <PZEM004Tv30.h>
#include "global.h"
#include "energy_data.h"

class PhaseA {
public:
    PhaseA() : _pzem(Serial1, PZEM1_RX, PZEM1_TX) {}

    PhaseData read() {
        // IMPORTANT: `_last` always stores the RAW meter values and is never
        // calibrated. Calibration is applied to the returned copy only. This
        // prevents the factor from being applied twice when one field of a read
        // fails (the stale value used to be re-scaled on every failed attempt).
        // Cumulative energy is handed to EnergyTracker unscaled; the tracker
        // calibrates new increments itself.
        PhaseData raw = _last;

        // If disconnected, skip blocking PZEM reads — retry every 10s so a sensor
        // that is wired up later is picked up quickly, without paying a Modbus
        // timeout every second in the meantime.
        if (_failCount >= MAX_FAILS && (int32_t)(millis() - _nextRetry) < 0) {
            raw.connected = false;
            raw.voltage = 0; raw.current = 0; raw.power = 0; raw.pf = 0;
            raw.energy = _last.energy; // preserve last valid cumulative energy
            return raw;                // do not touch _last
        }

        bool gotAny = false;

        float v = _pzem.voltage();
        if (!isnan(v) && v > 1 && v < 300) { raw.voltage = v; gotAny = true; }

        float c = _pzem.current();
        if (!isnan(c) && c >= 0 && c < 100) { raw.current = c; }

        float p = _pzem.power();
        if (!isnan(p) && p >= 0 && p < 30000) { raw.power = p; }

        float e = _pzem.energy();
        if (!isnan(e) && e >= 0 && e < PZEM_ENERGY_MAX) { raw.energy = e; }

        float pf = _pzem.pf();
        if (!isnan(pf) && pf >= 0 && pf <= 1) { raw.pf = pf; }

        if (gotAny) {
            _failCount = 0;
            _everSeen = true;
            raw.connected = true;
            raw.lastMs = millis();
            _nextRetry = 0;
        } else {
            _failCount++;
            // A phase that has never answered is NOT "connected with 0 W": with no
            // PZEM plugged in (board on USB only) that claimed a live phase and the
            // server stored fake zero snapshots. Only a sensor that answered before
            // gets the 3-read smoothing window for a transient timeout.
            raw.connected = _everSeen && _failCount < MAX_FAILS;
            if (!raw.connected) {
                raw.voltage = 0; raw.current = 0; raw.power = 0; raw.pf = 0;
                raw.energy = _last.energy;
                _nextRetry = millis() + 10000;
            }
        }

        _last = raw; // raw baseline (energy unscaled)

        PhaseData out = raw;
        if (g_calEnabled) {
            // Phase A → g_cal[0]. Voltage is scaled too: it feeds apparent power and the
            // stored V, so leaving it raw while current is corrected made S inconsistent.
            const CalibrationFactors& c = g_cal[0];
            if (c.voltage > 0) out.voltage = max(0.0f, out.voltage * c.voltage);
            out.current = max(0.0f, out.current * c.current + c.offset);
            out.power   = max(0.0f, out.power   * c.power);
            // PF is a measurement of its own (the PZEM derives it from the real
            // phase angle). It must NOT be recomputed as P/(V·I): current and
            // power are scaled independently, so that formula produced a
            // fabricated PF and silently discarded the module's own value.
            // `c.pf` is the declared correction factor for it.
            if (c.pf > 0) out.pf = constrain(out.pf * c.pf, 0.0f, 1.0f);
        }
        // Single source for S and Q: derived once from the final V, I and P.
        out.apparent = out.voltage * out.current;
        {
            const float q2 = out.apparent * out.apparent - out.power * out.power;
            out.reactive = (q2 > 0.0f) ? sqrtf(q2) : 0.0f;
        }
        return out;
    }

    float readFrequency() {
        if (_failCount >= MAX_FAILS) return _lastFreq;
        float f = _pzem.frequency();
        if (!isnan(f)) _lastFreq = f;
        return _lastFreq;
    }

    void resetEnergy() { _pzem.resetEnergy(); }

    PhaseData getLast() const { return _last; }
    float getLastFreq() const { return _lastFreq; }
    bool isConnected() const { return _everSeen && _failCount < MAX_FAILS; }

private:
    PZEM004Tv30 _pzem;
    PhaseData _last;
    float _lastFreq = 50.0;
    int _failCount = MAX_FAILS;   // start in "backoff" state: one probe, then 10 s
    bool _everSeen = false;       // has this phase ever answered since boot?
    unsigned long _nextRetry = 0; // 0 → the first probe happens immediately
};

#endif
