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

        // If disconnected, skip blocking PZEM reads — retry every 30s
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
            raw.connected = true;
            _nextRetry = 0;
        } else {
            _failCount++;
            raw.connected = _failCount < MAX_FAILS;
            if (!raw.connected) {
                raw.voltage = 0; raw.current = 0; raw.power = 0; raw.pf = 0;
                raw.energy = _last.energy;
                _nextRetry = millis() + 30000;
            }
        }

        _last = raw; // raw baseline (energy unscaled)

        PhaseData out = raw;
        if (g_calEnabled) {
            out.current = max(0.0f, out.current * g_cal.current + g_cal.offset);
            out.power   = max(0.0f, out.power   * g_cal.power);
            float apparent = out.voltage * out.current;
            out.pf = apparent > 0 ? constrain(out.power / apparent, 0.0f, 1.0f) : 0.0f;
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
    bool isConnected() const { return _failCount < MAX_FAILS; }

private:
    PZEM004Tv30 _pzem;
    PhaseData _last;
    float _lastFreq = 50.0;
    int _failCount = 0;
    unsigned long _nextRetry = 0;
};

#endif
