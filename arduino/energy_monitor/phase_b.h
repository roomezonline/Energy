#ifndef PHASE_B_H
#define PHASE_B_H

#include <PZEM004Tv30.h>
#include "global.h"
#include "energy_data.h"

class PhaseB {
public:
    PhaseB() : _pzem(Serial2, PZEM2_RX, PZEM2_TX) {}

    PhaseData read() {
        // `_last` keeps RAW meter values only; calibration is applied to the
        // returned copy so a partially failed read cannot compound the factor.
        PhaseData raw = _last;

        // If disconnected, skip blocking PZEM reads — retry every 30s
        if (_failCount >= MAX_FAILS && (int32_t)(millis() - _nextRetry) < 0) {
            raw.connected = false;
            raw.voltage = 0; raw.current = 0; raw.power = 0; raw.pf = 0;
            raw.energy = _last.energy;
            return raw; // do not touch _last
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

    void resetEnergy() { _pzem.resetEnergy(); }

    PhaseData getLast() const { return _last; }
    bool isConnected() const { return _failCount < MAX_FAILS; }

private:
    PZEM004Tv30 _pzem;
    PhaseData _last;
    int _failCount = 0;
    unsigned long _nextRetry = 0;
};

#endif
