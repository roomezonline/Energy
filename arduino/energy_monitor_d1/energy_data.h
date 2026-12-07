#ifndef ENERGY_DATA_H
#define ENERGY_DATA_H

#include <Arduino.h>

// Never emit NaN/Infinity — invalid JSON for the server ingestion API
static inline String _safeNum(float v, int dec) {
    if (isnan(v) || isinf(v)) return "0";
    return String(v, dec);
}

struct PhaseData {
    float voltage = 0;
    float current = 0;
    float power = 0;
    float pf = 0;
    // Apparent and reactive power are derived ONCE, here in the firmware, from
    // the already-calibrated V, I and P. The server stores these numbers and
    // must never rebuild them from V/I/P again (that was the dual-calculation
    // bug that produced a fake PF on the dashboard).
    float apparent = 0;   // S = V * I
    float reactive = 0;   // Q = sqrt(S^2 - P^2)
    float peakCurrent = 0;
    float peakPower = 0;
    float energy = 0;
    float delta = 0;
    bool connected = false;
    // millis() of the last successful meter read. Only diagnostics: /api/raw
    // reports the age so a "stale" value is not mistaken for a live one.
    uint32_t lastMs = 0;
};

struct WindowAgg {
    float minVoltage = 0, maxVoltage = 0;
    float minCurrent = 0, maxCurrent = 0;
    float minPower = 0, maxPower = 0;
    float avgVoltage = 0, avgCurrent = 0, avgPower = 0;
    float deltaEnergy = 0;
    bool valid = false;
};

struct OutagePayload {
    uint32_t outageStartEpoch = 0;
    float totalDeltaA = 0, totalDeltaB = 0, totalDeltaC = 0;
    float maxPeakA = 0, maxPeakB = 0, maxPeakC = 0;
    float maxPowerA = 0, maxPowerB = 0, maxPowerC = 0;
    bool hasData = false;
};

struct EnergyData {
    String deviceId;
    String timestamp;
    PhaseData phaseA;
    PhaseData phaseB;
    PhaseData phaseC;
    float frequency = 0;

    float temperature = 0;

    WindowAgg winA, winB, winC;
    OutagePayload outage;

    bool resetAck = false;

    // Calibration revision the device is actually applying. Echoed every publish so the
    // server can distinguish "pushed" from "applied"; 0 = never received a factor set.
    int calRev = 0;

    // Alarm rule revision the device is applying, and the highest server clear epoch it
    // has applied. The server uses both to avoid re-sending rules and to prove that a
    // server-side "clear alarms" really wiped this meter's local history.
    int alarmRev = 0;
    int alarmClearRev = 0;

    // True while a "clear alarms" pressed on the local page has not reached the server
    // yet. It is persisted in NVS, so a power cut between the local clear and the next
    // successful publish does not lose the request; the server answers alarmClearAck.
    bool alarmClearRequest = false;

    // Zero-touch enrolment: on first contact the device reports its Wi-Fi MAC, the
    // server derives a per-device key and returns it once. Empty afterwards.
    String deviceMac;

    // ---- Firmware OTA handshake ------------------------------------------------
    // Version compiled into the running image. Sent on every publish so the panel can
    // show what the hardware really runs instead of guessing it.
    String firmwareVersion;

    // Outcome of the last server-requested update. Repeated on every publish until one
    // succeeds, then cleared (the server settles the job from the job id + version).
    String otaJobId;
    String otaStatus;
    String otaError;

    String toJson() const {
        String j;
        j.reserve(640);
        j = "{";
        j += "\"deviceId\":\"";
        j += deviceId;
        j += "\"";

        // Sent only on the publish that provisions the device.
        if (deviceMac.length() > 0) {
            j += ",\"mac\":\"";
            j += deviceMac;
            j += "\"";
        }

        if (firmwareVersion.length() > 0) {
            j += ",\"firmwareVersion\":\"";
            j += firmwareVersion;
            j += "\"";
        }

        // Board identity, sent on every publish. The server uses it to pick this board's
        // OTA channel, so a D1 meter is never compared against - or sent - the classic
        // image. A build that predates the field sends nothing, which means "classic".
        j += ",\"hardwareTag\":\"" HW_TAG "\"";

        if (otaJobId.length() > 0 && otaStatus.length() > 0) {
            j += ",\"otaJobId\":\"";
            j += otaJobId;
            j += "\",\"otaStatus\":\"";
            j += otaStatus;
            j += "\"";
            if (otaError.length() > 0) {
                j += ",\"otaError\":\"";
                j += otaError;
                j += "\"";
            }
        }

        j += ",\"timestamp\":\"";
        j += timestamp;
        j += "\"";
        j += ",\"frequency\":";
        j += _safeNum(frequency, 2);
        j += ",\"temp\":";
        j += _safeNum(temperature, 1);

        j += ",\"resetAck\":";
        j += String(resetAck ? "true" : "false");

        j += ",\"calRev\":";
        j += String(calRev);

        j += ",\"alarmRev\":";
        j += String(alarmRev);
        j += ",\"alarmClearRev\":";
        j += String(alarmClearRev);
        // Sent only while a local clear is waiting for the server. The server resolves
        // this meter's open alarms and returns alarmClearAck in the same response.
        if (alarmClearRequest) j += ",\"alarmClearRequest\":true";

        auto addPhase = [&](const String& name, const PhaseData& p) {
            j += ",\"";
            j += name;
            j += "\":{";
            j += "\"voltage\":";
            j += _safeNum(p.voltage, 2);
            j += ",\"current\":";
            j += _safeNum(p.current, 2);
            j += ",\"power\":";
            j += _safeNum(p.power, 2);
            j += ",\"apparent\":";
            j += _safeNum(p.apparent, 2);
            j += ",\"reactive\":";
            j += _safeNum(p.reactive, 2);
            j += ",\"pf\":";
            j += _safeNum(p.pf, 2);
            j += ",\"energy\":";
            j += _safeNum(p.energy, 3);
            j += ",\"delta\":";
            j += _safeNum(p.delta, 4);
            j += ",\"peakCurrent\":";
            j += _safeNum(p.peakCurrent, 3);
            j += ",\"peakPower\":";
            j += _safeNum(p.peakPower, 1);
            j += ",\"connected\":";
            j += String(p.connected ? "true" : "false");
            j += "}";
        };

        auto addWin = [&](const String& name, const WindowAgg& w) {
            if (!w.valid) return;
            j += ",\"";
            j += name;
            j += "Win\":{";
            j += "\"mnV\":";
            j += String(w.minVoltage, 1);
            j += ",\"mxV\":";
            j += String(w.maxVoltage, 1);
            j += ",\"mnA\":";
            j += String(w.minCurrent, 3);
            j += ",\"mxA\":";
            j += String(w.maxCurrent, 3);
            j += ",\"mnW\":";
            j += String(w.minPower, 1);
            j += ",\"mxW\":";
            j += String(w.maxPower, 1);
            j += ",\"aV\":";
            j += String(w.avgVoltage, 1);
            j += ",\"aA\":";
            j += String(w.avgCurrent, 3);
            j += ",\"aW\":";
            j += String(w.avgPower, 1);
            j += ",\"dE\":";
            j += String(w.deltaEnergy, 3);
            j += "}";
        };

        addPhase("phaseA", phaseA);
        addPhase("phaseB", phaseB);
        addPhase("phaseC", phaseC);

        // Three-phase totals are computed ONCE here. The server stores this
        // object verbatim and must not add the phases up again.
        {
            const float tP = phaseA.power + phaseB.power + phaseC.power;
            const float tS = phaseA.apparent + phaseB.apparent + phaseC.apparent;
            const float tQ = phaseA.reactive + phaseB.reactive + phaseC.reactive;
            const float tPf = (tS > 0.001f) ? constrain(tP / tS, 0.0f, 1.0f) : 0.0f;
            j += ",\"total\":{\"power\":";
            j += _safeNum(tP, 2);
            j += ",\"apparent\":";
            j += _safeNum(tS, 2);
            j += ",\"reactive\":";
            j += _safeNum(tQ, 2);
            j += ",\"pf\":";
            j += _safeNum(tPf, 3);
            j += "}";
        }

        addWin("phaseA", winA);
        addWin("phaseB", winB);
        addWin("phaseC", winC);

        if (outage.hasData) {
            j += ",\"outage\":{";
            j += "\"sd\":";
            j += String(outage.outageStartEpoch);
            j += ",\"dA\":";
            j += String(outage.totalDeltaA, 4);
            j += ",\"maxA\":";
            j += String(outage.maxPeakA, 3);
            j += ",\"mwA\":";
            j += String(outage.maxPowerA, 1);
            j += ",\"dB\":";
            j += String(outage.totalDeltaB, 4);
            j += ",\"maxB\":";
            j += String(outage.maxPeakB, 3);
            j += ",\"mwB\":";
            j += String(outage.maxPowerB, 1);
            j += ",\"dC\":";
            j += String(outage.totalDeltaC, 4);
            j += ",\"maxC\":";
            j += String(outage.maxPeakC, 3);
            j += ",\"mwC\":";
            j += String(outage.maxPowerC, 1);
            j += "}";
        }

        j += "}";
        return j;
    }
};

#endif
