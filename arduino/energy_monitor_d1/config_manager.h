#ifndef CONFIG_MANAGER_H
#define CONFIG_MANAGER_H

#include <Arduino.h>
#include <Preferences.h>
#include "global.h"

class ConfigManager {
public:
    void begin() {
        _prefs.begin("energyCfg", false);

        // There is no local/server mode any more: the server is the single source of
        // truth and its rules are applied on every publish. Remove the legacy NVS key so
        // an upgraded board cannot keep a stale "local" flag around.
        _prefs.remove("localMode");
        _phaseCount = _prefs.getUChar("phaseCount", 3);
        _publishIntervalMs = _prefs.getInt("publishMs", PUBLISH_INTERVAL_MS);
        _overVoltageThreshold = _prefs.getFloat("ovThresh", 260.0);
        _underVoltageThreshold = _prefs.getFloat("uvThresh", 195.0);
        _overCurrentThreshold = _prefs.getFloat("ocThresh", 20.0);
        _phaseImbalanceThreshold = _prefs.getFloat("piThresh", 15.0);
        _lowPFThreshold = _prefs.getFloat("lpThresh", 0.80);
        _freqMinThreshold = _prefs.getFloat("fMinThresh", 49.5);
        _freqMaxThreshold = _prefs.getFloat("fMaxThresh", 50.5);
        _highPowerThreshold = _prefs.getFloat("hpThresh", 5000.0);
        _temperatureThreshold = _prefs.getFloat("tempThresh", 40.0);

        // Server-owned alarm switches. Default ON, so a board that upgrades keeps every
        // alarm until the panel says otherwise. The revision is what the meter echoes to
        // prove it applied the rule set; 0 means "never received one" (fresh/wiped board).
        _alarmOverVoltageEnabled    = _prefs.getUChar("aOv", 1) != 0;
        _alarmUnderVoltageEnabled   = _prefs.getUChar("aUv", 1) != 0;
        _alarmOverCurrentEnabled    = _prefs.getUChar("aI",  1) != 0;
        _alarmPhaseImbalanceEnabled = _prefs.getUChar("aImb", 1) != 0;
        _alarmLowPfEnabled          = _prefs.getUChar("aPf", 1) != 0;
        _alarmFrequencyEnabled      = _prefs.getUChar("aFq", 1) != 0;
        _alarmHighPowerEnabled      = _prefs.getUChar("aP",  1) != 0;
        _alarmTemperatureEnabled    = _prefs.getUChar("aTmp", 1) != 0;
        _alarmPhaseLossEnabled      = _prefs.getUChar("aLoss", 1) != 0;
        _alarmRevision = (int)_prefs.getUInt("alarmRev", 0);
        _alarmClearRev = (int)_prefs.getUInt("alarmClearRev", 0);
        // Mirrored alarm STATE, not rules. The .NET server is the only alarm engine:
        // it evaluates every condition and pushes the counts on every publish. They are
        // persisted so a reboot keeps showing the last known state until the first reply.
        _srvAlarmTotal    = (int)_prefs.getInt("srvAlarmTot", 0);
        _srvAlarmCritical = (int)_prefs.getInt("srvAlarmCrit", 0);
        _srvAlarmWarning  = (int)_prefs.getInt("srvAlarmWarn", 0);
        // A local clear pressed before the last power cut is still waiting for the server.
        _alarmClearRequestPending = _prefs.getUChar("alarmClrReq", 0) != 0;
        // Offset-only trim. The divider topology is a build-time fact (NTC_SENSOR_TO_VCC
        // in global.h), so there is nothing to switch at runtime, and a stored one-point
        // gain from an older build is deliberately ignored: a stale ratio would silently
        // skew the reading the operator is trying to trim with an offset.
        _tempOffsetC = _prefs.getFloat("tempOffC", NTC_DEFAULT_OFFSET_C);
        if (!isfinite(_tempOffsetC) || _tempOffsetC < -20.0f || _tempOffsetC > 20.0f)
            _tempOffsetC = NTC_DEFAULT_OFFSET_C;
        _applyNtcConfig(false);
        _apiKey = _prefs.getString("apiKey", "");
        if (_apiKey.length() > 0 && !isValidApiKeyString(_apiKey)) {
            // A key written by an older firmware (or garbage in NVS) would be injected
            // into an HTTP header. Drop it rather than send a malformed request forever.
            LOGF("[CONFIG] Stored API key rejected (len=%d, invalid chars) — cleared\n",
                 _apiKey.length());
            _apiKey = "";
            _prefs.remove("apiKey");
        }
        LOGF("[CONFIG] loaded from NVS (publishMs=%d, key=%s)\n",
            _publishIntervalMs, _apiKey.length() ? "set" : "none");
    }

    // Apply ONLY the clock from any server response (2xx or 4xx). A rejected publish
    // still carries "serverTime"; using it keeps the clock disciplined instead of
    // freezing the dashboard at the last successful sync.
    void syncClockOnly(const String& json) {
        _syncTimeFromServer(json);
    }

    void parseAndApply(const String& json) {
        // Time sync always runs: a battery-less device whose RTC was lost must be able
        // to recover its clock from any server response.
        _syncTimeFromServer(json);

        // Key provisioning is a credential issued by the server, not a local setting.
        _applyKeyFromServer(json);

        // Calibration is a measurement correction owned by the server panel. Applied
        // once per revision so a repeated response never re-writes NVS.
        {
            bool rFound;
            int rev = _extractInt(json, "\"calRev\":", rFound);
            if (rFound && _applyCalFromJson(json, true, rev)) saveCalibration();
        }

        // Alarm rules are server-owned safety policy. A rule set is accepted only once per
        // revision; the meter echoes the revision on every publish and a wiped board (0)
        // heals itself on its next publish.
        {
            bool rFound;
            int rev = _extractInt(json, "\"alarmRev\":", rFound);
            if (rFound && rev > 0 && rev != _alarmRevision) {
                bool any = false;
                bool f;
                int v;

                v = _extractInt(json, "\"alarmOverVoltage\":", f);
                if (f) { _alarmOverVoltageEnabled = (v != 0); any = true; }
                v = _extractInt(json, "\"alarmUnderVoltage\":", f);
                if (f) { _alarmUnderVoltageEnabled = (v != 0); any = true; }
                v = _extractInt(json, "\"alarmOverCurrent\":", f);
                if (f) { _alarmOverCurrentEnabled = (v != 0); any = true; }
                v = _extractInt(json, "\"alarmPhaseImbalance\":", f);
                if (f) { _alarmPhaseImbalanceEnabled = (v != 0); any = true; }
                v = _extractInt(json, "\"alarmLowPf\":", f);
                if (f) { _alarmLowPfEnabled = (v != 0); any = true; }
                v = _extractInt(json, "\"alarmFrequency\":", f);
                if (f) { _alarmFrequencyEnabled = (v != 0); any = true; }
                v = _extractInt(json, "\"alarmHighPower\":", f);
                if (f) { _alarmHighPowerEnabled = (v != 0); any = true; }
                v = _extractInt(json, "\"alarmTemperature\":", f);
                if (f) { _alarmTemperatureEnabled = (v != 0); any = true; }
                v = _extractInt(json, "\"alarmPhaseLoss\":", f);
                if (f) { _alarmPhaseLossEnabled = (v != 0); any = true; }

                if (any) {
                    _alarmRevision = rev;
                    _configDirty = true;
                    LOGF("[CONFIG] Alarm rules applied (rev %d): ov=%d uv=%d i=%d imb=%d pf=%d fq=%d p=%d tmp=%d loss=%d\n",
                         _alarmRevision, _alarmOverVoltageEnabled, _alarmUnderVoltageEnabled,
                         _alarmOverCurrentEnabled, _alarmPhaseImbalanceEnabled, _alarmLowPfEnabled,
                         _alarmFrequencyEnabled, _alarmHighPowerEnabled, _alarmTemperatureEnabled,
                         _alarmPhaseLossEnabled);
                }
            }

            // Server-side "clear alarms" epoch. A newer number is applied by the main loop
            // (see confirmAlarmClear) and then confirmed back to the server.
            int clearRev = _extractInt(json, "\"alarmClearRev\":", rFound);
            if (rFound && clearRev > _alarmClearRev) {
                _pendingAlarmClearRev = clearRev;
                _alarmClearPending = true;
            }

            // Acknowledgement of a clear this meter requested from its local page. The
            // request flag is persisted, so it survives a reboot and is retried until the
            // server answers. Clearing it here stops it riding every later publish.
            int clearAck = _extractInt(json, "\"alarmClearAck\":", rFound);
            if (rFound && clearAck != 0 && _alarmClearRequestPending) {
                _alarmClearRequestPending = false;
                _prefs.putUChar("alarmClrReq", 0);
                LOGD("[CONFIG] Server confirmed the local alarm clear\n");
            }
        }

        // ── Server-owned alarm STATE ────────────────────────────────────────────────
        // The .NET server evaluates every alarm rule and sends the resulting counts with
        // each publish response (three small integers). The meter does not evaluate any
        // rule: it mirrors these counts for the LED and the local page, so what the board
        // shows and what the dashboard shows are always the same decision. The counts are
        // persisted (only on change, to spare the flash) so a reboot or a link drop keeps
        // the last known state instead of inventing one.
        {
            bool f;
            bool changed = false;
            int v = _extractInt(json, "\"alarmCritical\":", f);
            if (f && v != _srvAlarmCritical) { _srvAlarmCritical = v; changed = true; }
            v = _extractInt(json, "\"alarmWarning\":", f);
            if (f && v != _srvAlarmWarning) { _srvAlarmWarning = v; changed = true; }
            v = _extractInt(json, "\"alarmTotal\":", f);
            if (f && v != _srvAlarmTotal) { _srvAlarmTotal = v; changed = true; }
            if (f) _srvAlarmSyncedMs = millis();
            if (changed) _saveToNvs();
        }

        bool found;
        int iv;
        float fv;

        iv = _extractInt(json, "\"publishIntervalMs\":", found);
        if (found && iv > 0 && iv != _publishIntervalMs) { _publishIntervalMs = iv; _configDirty = true; }

        fv = _extractFloat(json, "\"overVoltage\":", found);
        if (found && fv != _overVoltageThreshold) { _overVoltageThreshold = fv; _configDirty = true; }

        fv = _extractFloat(json, "\"underVoltage\":", found);
        if (found && fv != _underVoltageThreshold) { _underVoltageThreshold = fv; _configDirty = true; }

        fv = _extractFloat(json, "\"overCurrent\":", found);
        if (found && fv != _overCurrentThreshold) { _overCurrentThreshold = fv; _configDirty = true; }

        fv = _extractFloat(json, "\"phaseImbalance\":", found);
        if (found && fv != _phaseImbalanceThreshold) { _phaseImbalanceThreshold = fv; _configDirty = true; }

        fv = _extractFloat(json, "\"lowPF\":", found);
        if (found && fv != _lowPFThreshold) { _lowPFThreshold = fv; _configDirty = true; }

        fv = _extractFloat(json, "\"freqMin\":", found);
        if (found && fv != _freqMinThreshold) { _freqMinThreshold = fv; _configDirty = true; }

        fv = _extractFloat(json, "\"freqMax\":", found);
        if (found && fv != _freqMaxThreshold) { _freqMaxThreshold = fv; _configDirty = true; }

        fv = _extractFloat(json, "\"highPower\":", found);
        if (found && fv != _highPowerThreshold) { _highPowerThreshold = fv; _configDirty = true; }

        fv = _extractFloat(json, "\"temperatureThreshold\":", found);
        if (found && fv != _temperatureThreshold) { _temperatureThreshold = fv; _configDirty = true; }

        // NTC temperature offset is server-owned now. It is pushed with every publish so
        // a replaced sensor/board can be re-trimmed from the panel; clamp to the same
        // -20..20 range the server enforces and apply it immediately.
        fv = _extractFloat(json, "\"tempOffsetC\":", found);
        if (found && isfinite(fv) && fv >= -20.0f && fv <= 20.0f && fv != _tempOffsetC) {
            _tempOffsetC = fv;
            _configDirty = true;
            _ntcChanged = true;
        }
        if (_ntcChanged) {
            _applyNtcConfig();
            _ntcChanged = false;
        }

        iv = _extractInt(json, "\"phaseCount\":", found);
        if (found && iv >= 1 && iv <= 3 && iv != _phaseCount) { _phaseCount = iv; _configDirty = true; }

        // Extract Persian date/time from server response
        bool ptFound;
        String ptStr = _extractStr(json, "\"persianTime\":\"", ptFound);
        if (ptFound && ptStr.length() > 0) {
            g_persianTime = ptStr;
            LOGF("[CONFIG] Persian time extracted: '%s'\n", ptStr.c_str());
        } else {
            LOGF("[CONFIG] Persian time NOT found (found=%d, len=%d)\n", ptFound, ptStr.length());
        }

        // (serverTime is applied at the top of parseAndApply, so it is always honoured.)

        if (_publishIntervalMs < 1000) { _publishIntervalMs = PUBLISH_INTERVAL_MS; _configDirty = true; }
        if (_configDirty) {
            _saveToNvs();
            _configDirty = false;
            LOGD("[CONFIG] Updated from server and saved to NVS");
        }
    }

    String toJson() const {
        String j;
        j.reserve(1100);
        j += "{";
        j += "\"publishIntervalMs\":" + String(_publishIntervalMs);
        j += ",\"phaseCount\":" + String(_phaseCount);
        j += ",\"overVoltage\":" + String(_overVoltageThreshold, 1);
        j += ",\"underVoltage\":" + String(_underVoltageThreshold, 1);
        j += ",\"overCurrent\":" + String(_overCurrentThreshold, 1);
        j += ",\"phaseImbalance\":" + String(_phaseImbalanceThreshold, 1);
        j += ",\"lowPF\":" + String(_lowPFThreshold, 2);
        j += ",\"freqMin\":" + String(_freqMinThreshold, 1);
        j += ",\"freqMax\":" + String(_freqMaxThreshold, 1);
        j += ",\"highPower\":" + String(_highPowerThreshold, 1);
        j += ",\"temperatureThreshold\":" + String(_temperatureThreshold, 1);
        // NTC calibration + live diagnostics. The device page shows the raw millivolts
        // and resistance so a wiring/sensor problem can be diagnosed remotely without
        // the serial console (UART0 is used by PZEM3).
        j += ",\"tempOffsetC\":" + String(_tempOffsetC, 2);
        j += ",\"tempNowC\":" + String(g_ntcLastC, 1);
        j += ",\"tempRawMv\":" + String(g_ntcLastMv);
        j += ",\"tempRawOhm\":" + String(g_ntcLastOhm, 0);
        j += ",\"tempValid\":" + String(g_ntcValid ? "true" : "false");
        j += ",\"serverReachable\":" + String(_serverReachable ? "true" : "false");
        j += ",\"sensorType\":" + String((int)g_sensorType);
        j += ",\"calEnabled\":" + String(g_calEnabled ? "true" : "false");
        j += ",\"apiKeySet\":" + String(_apiKey.length() > 0 ? "true" : "false");
        j += ",\"pendingApproval\":" + String(_pendingApproval ? "true" : "false");
        // Per-phase factor set. Keys mirror the server panel and the local editor
        // (v/i/p/pf/e/o), so the same code reads all three.
        j += ",\"calRev\":" + String(g_calRev);
        // Alarm rule revision + applied clear epoch, for the local diagnostics page.
        j += ",\"alarmRev\":" + String(_alarmRevision);
        j += ",\"alarmClearRev\":" + String(_alarmClearRev);
        // Open alarms as decided by the .NET server (mirror, not a local evaluation).
        j += ",\"alarmTotal\":" + String(_srvAlarmTotal);
        j += ",\"alarmCritical\":" + String(_srvAlarmCritical);
        j += ",\"alarmWarning\":" + String(_srvAlarmWarning);
        // The enable flags currently in force. They are loaded from NVS at boot, so the
        // local page can show the complete rule set the meter is enforcing even when it
        // has no server link (power cut, Internet down). Read-only on this page.
        j += ",\"alarmEnabled\":{";
        j += "\"ov\":"   + String(_alarmOverVoltageEnabled ? 1 : 0);
        j += ",\"uv\":"  + String(_alarmUnderVoltageEnabled ? 1 : 0);
        j += ",\"i\":"   + String(_alarmOverCurrentEnabled ? 1 : 0);
        j += ",\"imb\":" + String(_alarmPhaseImbalanceEnabled ? 1 : 0);
        j += ",\"pf\":"  + String(_alarmLowPfEnabled ? 1 : 0);
        j += ",\"fq\":"  + String(_alarmFrequencyEnabled ? 1 : 0);
        j += ",\"p\":"   + String(_alarmHighPowerEnabled ? 1 : 0);
        j += ",\"tmp\":" + String(_alarmTemperatureEnabled ? 1 : 0);
        j += ",\"loss\":"+ String(_alarmPhaseLossEnabled ? 1 : 0);
        j += "}";
        j += ",\"cal\":{";
        for (int p = 0; p < 3; p++) {
            if (p > 0) j += ",";
            j += "\"";
            j += (char)('a' + p);
            j += "\":{";
            j += "\"v\":" + String(g_cal[p].voltage, 4);
            j += ",\"i\":" + String(g_cal[p].current, 4);
            j += ",\"p\":" + String(g_cal[p].power, 4);
            j += ",\"pf\":" + String(g_cal[p].pf, 4);
            j += ",\"e\":" + String(g_cal[p].energy, 4);
            j += ",\"o\":" + String(g_cal[p].offset, 4);
            j += "}";
        }
        j += "}";
        j += "}";
        return j;
    }

    int getPhaseCount() const { return _phaseCount; }
    int getPublishIntervalMs() const { return _publishIntervalMs; }
    float getOverVoltageThreshold() const { return _overVoltageThreshold; }
    float getUnderVoltageThreshold() const { return _underVoltageThreshold; }
    float getOverCurrentThreshold() const { return _overCurrentThreshold; }
    float getPhaseImbalanceThreshold() const { return _phaseImbalanceThreshold; }
    float getLowPFThreshold() const { return _lowPFThreshold; }
    float getFreqMinThreshold() const { return _freqMinThreshold; }
    float getFreqMaxThreshold() const { return _freqMaxThreshold; }
    float getHighPowerThreshold() const { return _highPowerThreshold; }
    float getTemperatureThreshold() const { return _temperatureThreshold; }
    float getTempOffsetC() const { return _tempOffsetC; }

    // Server-owned alarm switches (see parseAndApply).
    bool getAlarmOverVoltageEnabled() const { return _alarmOverVoltageEnabled; }
    bool getAlarmUnderVoltageEnabled() const { return _alarmUnderVoltageEnabled; }
    bool getAlarmOverCurrentEnabled() const { return _alarmOverCurrentEnabled; }
    bool getAlarmPhaseImbalanceEnabled() const { return _alarmPhaseImbalanceEnabled; }
    bool getAlarmLowPfEnabled() const { return _alarmLowPfEnabled; }
    bool getAlarmFrequencyEnabled() const { return _alarmFrequencyEnabled; }
    bool getAlarmHighPowerEnabled() const { return _alarmHighPowerEnabled; }
    bool getAlarmTemperatureEnabled() const { return _alarmTemperatureEnabled; }
    bool getAlarmPhaseLossEnabled() const { return _alarmPhaseLossEnabled; }
    int getAlarmRevision() const { return _alarmRevision; }
    int getAlarmClearRevision() const { return _alarmClearRev; }

    // Server-owned alarm STATE (mirrored, never computed here). The LED and the local
    // page read these; the .NET server is the only thing that can change them.
    int getServerAlarmTotal() const { return _srvAlarmTotal; }
    int getServerAlarmCritical() const { return _srvAlarmCritical; }
    int getServerAlarmWarning() const { return _srvAlarmWarning; }
    unsigned long getServerAlarmSyncMs() const { return _srvAlarmSyncedMs; }

    /// The server's open-alarm set is empty (operator cleared it, or this meter just
    /// confirmed a clear epoch). Wipe the mirror immediately so the LED goes back to
    /// green without waiting for the next publish.
    void resetServerAlarmState() {
        _srvAlarmTotal = 0;
        _srvAlarmCritical = 0;
        _srvAlarmWarning = 0;
        _srvAlarmSyncedMs = millis();
        _prefs.putInt("srvAlarmTot", 0);
        _prefs.putInt("srvAlarmCrit", 0);
        _prefs.putInt("srvAlarmWarn", 0);
    }

    /// True when the server advanced its clear epoch and the mirrored state still has to
    /// be wiped. The main loop calls resetServerAlarmState() then confirmAlarmClear().
    bool hasPendingAlarmClear() const { return _alarmClearPending; }
    int getPendingAlarmClearRevision() const { return _pendingAlarmClearRev; }

    /// Queue a clear that was pressed on the meter's own page. The caller has already
    /// wiped the local history; this flag is persisted and rides every publish until the
    /// server answers alarmClearAck, so a reboot or a long outage cannot lose it.
    void requestAlarmClear() {
        if (_alarmClearRequestPending) return;
        _alarmClearRequestPending = true;
        _prefs.putUChar("alarmClrReq", 1);
        LOGD("[CONFIG] Local alarm clear queued for the server\n");
    }
    bool hasPendingAlarmClearRequest() const { return _alarmClearRequestPending; }

    void confirmAlarmClear() {
        if (!_alarmClearPending) return;
        _alarmClearRev = _pendingAlarmClearRev;
        _prefs.putUInt("alarmClearRev",
                       (uint32_t)(_alarmClearRev < 0 ? 0 : _alarmClearRev));
        _alarmClearPending = false;
        resetServerAlarmState();
        LOGF("[CONFIG] Alarm state mirrored from server: cleared (epoch %d)\n", _alarmClearRev);
    }
    String getApiKey() const { return _apiKey; }
    bool hasApiKey() const { return _apiKey.length() > 0; }
    bool isPendingApproval() const { return _pendingApproval; }

    // True exactly once after a server-issued key was committed to NVS. The main
    // loop uses it to publish immediately instead of waiting out the interval.
    bool consumeKeyUpdated() {
        bool v = _keyUpdated;
        _keyUpdated = false;
        return v;
    }

    void setServerReachable(bool r) { _serverReachable = r; }
    bool isServerReachable() const { return _serverReachable; }

    // Last publish outcome (HTTP code + reason), so the device page can explain an
    // offline server instead of just showing a red banner. Negative code = transport
    // error, 0 = no publish attempted yet.
    void setServerStatus(int code, const String& err) {
        _serverStatus = code;
        _serverStatusErr = err;
    }
    int getServerStatus() const { return _serverStatus; }
    String getServerStatusErr() const { return _serverStatusErr; }

    // True when the server asks the device to reset its tracked consumption data
    // (sent once; the device acls via resetAck in the next publish payload).
    bool isResetDataPending(const String& json) {
        bool found;
        int v = _extractInt(json, "\"resetData\":", found);
        return found && v != 0;
    }

    void printConfig(Stream& s) const {
        s.printf("[CONFIG] source=server publishMs=%d\n", _publishIntervalMs);
        s.printf("  overV=%.1f underV=%.1f overI=%.1f imbalance=%.1f\n",
            _overVoltageThreshold, _underVoltageThreshold, _overCurrentThreshold, _phaseImbalanceThreshold);
        s.printf("  lowPF=%.2f fMin=%.1f fMax=%.1f highP=%.1f\n",
            _lowPFThreshold, _freqMinThreshold, _freqMaxThreshold, _highPowerThreshold);
    }

    void loadCalibration() {
        // Load the last applied factor set from NVS at boot.
        g_sensorType = (SensorType)_prefs.getUChar("sensorType", SENSOR_CLAMP);

        // 9.18: ONE neutral factor set per phase, stored under "calA_*".."calC_*".
        //
        // The legacy single-set keys (cal_cur = 2.05, cal_pwr = 2.10, cal_pf = 1.02)
        // were a factory multiplier, not a calibration: they made the meter over-read
        // by ~2x and there was no record of where the number came from. They are
        // deliberately IGNORED here. A meter that upgrades keeps its raw readings
        // until the panel pushes a real factor set, which happens on the first publish
        // because the server-side revision starts at 1 and this build reports 0.
        if (_prefs.isKey("cal_cur") && !_prefs.isKey("calA_i")) {
            LOGF("[CONFIG] Legacy calibration keys present (cal_cur=%.2f) and ignored; "
                 "factors start neutral until the server panel sends a set\n",
                 _prefs.getFloat("cal_cur", 1.0f));
        }

        const char* ph[3] = {"A", "B", "C"};
        for (int p = 0; p < 3; p++) {
            CalibrationFactors& c = g_cal[p];
            String base = String("cal") + ph[p] + "_";
            c.voltage = _prefs.getFloat((base + "v").c_str(), 1.0f);
            c.current = _prefs.getFloat((base + "i").c_str(), 1.0f);
            c.power   = _prefs.getFloat((base + "p").c_str(), 1.0f);
            c.pf      = _prefs.getFloat((base + "pf").c_str(), 1.0f);
            c.energy  = _prefs.getFloat((base + "e").c_str(), c.power);
            c.offset  = _prefs.getFloat((base + "o").c_str(), 0.0f);

            // A stored value that is physically impossible is dropped rather than used.
            if (!(c.voltage > 0.1f && c.voltage < 10.0f)) c.voltage = 1.0f;
            if (!(c.current > 0.1f && c.current < 10.0f)) c.current = 1.0f;
            if (!(c.power   > 0.1f && c.power   < 10.0f)) c.power   = 1.0f;
            if (!(c.pf      > 0.1f && c.pf      < 10.0f)) c.pf      = 1.0f;
            if (!(c.energy  > 0.1f && c.energy  < 10.0f)) c.energy  = c.power;
            if (!(c.offset >= -50.0f && c.offset <= 50.0f)) c.offset = 0.0f;
        }

        // Revision of the set this board is actually applying. Persisted so a reboot
        // does not re-apply (and re-ack) the same revision forever.
        g_calRev = (int)_prefs.getUInt("calRev", 0);
        g_calEnabled  = _prefs.getUChar("calEnabled", 1);  // default: ON

        LOGF("[CONFIG] Loaded calibration rev=%d sensor=%d enabled=%d\n",
             g_calRev, g_sensorType, g_calEnabled);
        for (int p = 0; p < 3; p++) {
            LOGF("  phase %c: v=%.4f i=%.4f p=%.4f pf=%.4f e=%.4f off=%.3f\n",
                 'A' + p, g_cal[p].voltage, g_cal[p].current, g_cal[p].power,
                 g_cal[p].pf, g_cal[p].energy, g_cal[p].offset);
        }
        _warnIfCalibrationInconsistent();
    }

    void saveCalibration() {
        // Persist the per-phase set plus the applied revision.
        const char* ph[3] = {"A", "B", "C"};
        for (int p = 0; p < 3; p++) {
            CalibrationFactors& c = g_cal[p];
            String base = String("cal") + ph[p] + "_";
            _prefs.putFloat((base + "v").c_str(), c.voltage);
            _prefs.putFloat((base + "i").c_str(), c.current);
            _prefs.putFloat((base + "p").c_str(), c.power);
            _prefs.putFloat((base + "pf").c_str(), c.pf);
            _prefs.putFloat((base + "e").c_str(), c.energy);
            _prefs.putFloat((base + "o").c_str(), c.offset);
        }
        _prefs.putUInt("calRev", (uint32_t)(g_calRev < 0 ? 0 : g_calRev));
        _prefs.putUChar("sensorType", (uint8_t)g_sensorType);
        _prefs.putUChar("calEnabled", g_calEnabled ? 1 : 0);
        LOGD("[CONFIG] Calibration saved to NVS");
    }

private:
    int _phaseCount = 3;
    bool _serverReachable = false;
    int  _serverStatus = 0;
    String _serverStatusErr;
    bool _configDirty = false;
    int _publishIntervalMs = PUBLISH_INTERVAL_MS;
    float _overVoltageThreshold = 260.0;
    float _underVoltageThreshold = 195.0;
    float _overCurrentThreshold = 20.0;
    float _phaseImbalanceThreshold = 15.0;
    float _lowPFThreshold = 0.80;
    float _freqMinThreshold = 49.5;
    float _freqMaxThreshold = 50.5;
    float _highPowerThreshold = 5000.0;
    float _temperatureThreshold = 40.0;

    // Per-alarm enable switches + revision handshake (server-owned).
    bool _alarmOverVoltageEnabled = true;
    bool _alarmUnderVoltageEnabled = true;
    bool _alarmOverCurrentEnabled = true;
    bool _alarmPhaseImbalanceEnabled = true;
    bool _alarmLowPfEnabled = true;
    bool _alarmFrequencyEnabled = true;
    bool _alarmHighPowerEnabled = true;
    bool _alarmTemperatureEnabled = true;
    bool _alarmPhaseLossEnabled = true;
    int  _alarmRevision = 0;
    int  _alarmClearRev = 0;
    bool _alarmClearRequestPending = false;
    int  _pendingAlarmClearRev = 0;
    bool _alarmClearPending = false;

    // Mirrored alarm state pushed by the server (see parseAndApply).
    int  _srvAlarmTotal = 0;
    int  _srvAlarmCritical = 0;
    int  _srvAlarmWarning = 0;
    unsigned long _srvAlarmSyncedMs = 0;

    float _tempOffsetC = NTC_DEFAULT_OFFSET_C;
    bool  _ntcChanged = false;
    String _apiKey;
    bool _keyUpdated = false;
    bool _pendingApproval = false;

    Preferences _prefs;

    // Server-issued credentials and state. Called from parseAndApply on every response,
    // so a wiped board can enrol itself on its next publish.
    //   "apiKey":"<43 chars>"     — present exactly once, on the publish that provisions
    //                               the device. Written to NVS with verification; a failed
    //                               write is retried and logged loudly, because losing it
    //                               would leave the device unable to authenticate.
    //   "pendingApproval":true    — the key exists but a SuperAdmin has not approved the
    //                               meter yet; publishes are answered, data is not saved.
    void _applyKeyFromServer(const String& json) {
        bool found;
        String k = _extractStr(json, "\"apiKey\":\"", found);
        if (found && k.length() > 0) {
            if (!isValidApiKeyString(k)) {
                LOGF("[CONFIG] Server API key rejected: invalid format (len=%d)\n", k.length());
            } else if (k != _apiKey) {
                bool stored = false;
                for (int attempt = 0; attempt < 3 && !stored; attempt++) {
                    _prefs.putString("apiKey", k);
                    stored = (_prefs.getString("apiKey", "") == k);
                }
                // Keep the key in RAM even if NVS refused it: the meter must be able to
                // authenticate now, and the server re-sends the derived key on the next
                // keyless publish after a reboot, so a full NVS partition is recoverable.
                _apiKey = k;
                _keyUpdated = true;
                if (stored) {
                    LOGF("[CONFIG] *** Device key received from server and saved (len=%d) ***\n",
                         k.length());
                } else {
                    LOGF("[CONFIG] *** WARNING: device key NVS write failed; using it from RAM. "
                         "It will be re-requested after reboot. ***\n");
                }
            }
        }

        int pa = _extractInt(json, "\"pendingApproval\":", found);
        if (found) {
            bool pending = (pa != 0);
            if (pending != _pendingApproval) {
                _pendingApproval = pending;
                if (pending)
                    LOGF("[CONFIG] Device key is PENDING admin approval - data is not being saved\n");
                else
                    LOGF("[CONFIG] Device key approved - data is now being saved\n");
            }
        }
    }

    // Parse the UTC "serverTime" field from any server response and discipline
    // both the DS3231 and the ESP32 software clock. Called on every publish response,
    // so the clock can never be stranded.
    void _syncTimeFromServer(const String& json) {
        bool stFound;
        String stStr = _extractStr(json, "\"serverTime\":\"", stFound);
        if (!stFound || stStr.length() < 19) {
            LOGD("[CONFIG] No serverTime in response — clock unchanged");
            return;
        }

        int y = 0, M = 0, d = 0, h = 0, m = 0, s = 0;
        if (sscanf(stStr.c_str(), "%d-%d-%dT%d:%d:%d", &y, &M, &d, &h, &m, &s) != 6) {
            LOGF("[CONFIG] Cannot parse serverTime '%s'\n", stStr.c_str());
            return;
        }
        rtcManager.syncFromServer(y, M, d, h, m, s);
    }

    void _saveToNvs() {
        _prefs.putUChar("phaseCount", (uint8_t)_phaseCount);
        _prefs.putInt("publishMs", _publishIntervalMs);
        _prefs.putFloat("ovThresh", _overVoltageThreshold);
        _prefs.putFloat("uvThresh", _underVoltageThreshold);
        _prefs.putFloat("ocThresh", _overCurrentThreshold);
        _prefs.putFloat("piThresh", _phaseImbalanceThreshold);
        _prefs.putFloat("lpThresh", _lowPFThreshold);
        _prefs.putFloat("fMinThresh", _freqMinThreshold);
        _prefs.putFloat("fMaxThresh", _freqMaxThreshold);
        _prefs.putFloat("hpThresh", _highPowerThreshold);
        _prefs.putFloat("tempThresh", _temperatureThreshold);
        _prefs.putFloat("tempOffC", _tempOffsetC);
        _prefs.putUChar("aOv", _alarmOverVoltageEnabled ? 1 : 0);
        _prefs.putUChar("aUv", _alarmUnderVoltageEnabled ? 1 : 0);
        _prefs.putUChar("aI",  _alarmOverCurrentEnabled ? 1 : 0);
        _prefs.putUChar("aImb", _alarmPhaseImbalanceEnabled ? 1 : 0);
        _prefs.putUChar("aPf", _alarmLowPfEnabled ? 1 : 0);
        _prefs.putUChar("aFq", _alarmFrequencyEnabled ? 1 : 0);
        _prefs.putUChar("aP",  _alarmHighPowerEnabled ? 1 : 0);
        _prefs.putUChar("aTmp", _alarmTemperatureEnabled ? 1 : 0);
        _prefs.putUChar("aLoss", _alarmPhaseLossEnabled ? 1 : 0);
        _prefs.putUInt("alarmRev", (uint32_t)(_alarmRevision < 0 ? 0 : _alarmRevision));
        _prefs.putString("apiKey", _apiKey);
    }

    // Publish the in-RAM calibration to the sensor. revision++ makes TempSensor drop
    // its EWMA history so the next sample is the corrected value, not a blend.
    void _applyNtcConfig(bool bumpRevision = true) {
        g_ntcCal.resGain = NTC_DEFAULT_GAIN;
        g_ntcCal.offsetC = _tempOffsetC;
        g_ntcCal.toVcc = (NTC_SENSOR_TO_VCC != 0);
        if (bumpRevision) g_ntcCal.revision++;
    }

    // Energy (billed) and power (displayed) are derived from the same PZEM
    // measurement. Divergent factors silently make the invoice disagree with
    // the instantaneous readings, so make it impossible to miss in the log.
    void _warnIfCalibrationInconsistent() {
        for (int p = 0; p < 3; p++) {
            if (g_cal[p].power <= 0 || g_cal[p].energy <= 0) continue;
            const float ratio = g_cal[p].energy / g_cal[p].power;
            if (ratio < 0.97f || ratio > 1.03f) {
                LOGF("[CAL] *** WARNING: phase %c energy factor %.3f != power factor %.3f (ratio %.3f) ***\n",
                     'A' + p, g_cal[p].energy, g_cal[p].power, ratio);
                LOGF("[CAL] *** Billed kWh and displayed kW disagree. Set both from the panel. ***\n");
            }
        }
    }

    static bool _validGain(float v) { return v >= 0.1f && v <= 10.0f; }
    static bool _validOffset(float v) { return v >= -50.0f && v <= 50.0f; }

    /// Apply a per-phase factor set from a payload that uses the shared key names
    /// calVA..calOC (quantity letter + phase letter), plus optional "calEnabled".
    ///
    /// `fromServer` turns this into a versioned apply: the set is used only when the
    /// revision differs from the one already stored, so a repeated response never
    /// re-writes NVS, and a board that was replaced / wiped (revision 0) heals itself
    /// on its next publish. Calibration is only ever written by the server panel now.
    /// Returns true when at least one value changed.
    bool _applyCalFromJson(const String& json, bool fromServer, int revision) {
        bool found;
        bool changed = false;
        bool anyFactor = false;

        if (fromServer) {
            if (revision <= 0) return false;
            if (revision == g_calRev) return false;
        }

        // Whole-set enable switch (sent by the server panel).
        {
            int en = _extractInt(json, "\"calEnabled\":", found);
            if (found) {
                anyFactor = true;
                const bool v = (en != 0);
                if (v != g_calEnabled) { g_calEnabled = v; changed = true; }
            }
        }

        const char* ph[3] = {"A", "B", "C"};
        for (int p = 0; p < 3; p++) {
            CalibrationFactors& c = g_cal[p];
            // The quantity letter sits in the middle: calVA / calIA / calPA / calPfA ...
            String k;
            float v;

            k = String("\"calV") + ph[p] + "\":";   v = _extractFloat(json, k, found);
            if (found) { anyFactor = true; if (_validGain(v) && v != c.voltage) { c.voltage = v; changed = true; } }

            k = String("\"calI") + ph[p] + "\":";   v = _extractFloat(json, k, found);
            if (found) { anyFactor = true; if (_validGain(v) && v != c.current) { c.current = v; changed = true; } }

            k = String("\"calP") + ph[p] + "\":";   v = _extractFloat(json, k, found);
            if (found) { anyFactor = true; if (_validGain(v) && v != c.power) { c.power = v; changed = true; } }

            k = String("\"calPf") + ph[p] + "\":";  v = _extractFloat(json, k, found);
            if (found) { anyFactor = true; if (_validGain(v) && v != c.pf) { c.pf = v; changed = true; } }

            k = String("\"calE") + ph[p] + "\":";   v = _extractFloat(json, k, found);
            if (found) { anyFactor = true; if (_validGain(v) && v != c.energy) { c.energy = v; changed = true; } }

            k = String("\"calO") + ph[p] + "\":";   v = _extractFloat(json, k, found);
            if (found) { anyFactor = true; if (_validOffset(v) && v != c.offset) { c.offset = v; changed = true; } }
        }

        if (fromServer && revision > 0) {
            // Claim the revision ONLY if a real factor set arrived. Echoing a revision we
            // never applied would make the panel show a green tick for a set the meter is
            // not using — the exact failure mode this whole mechanism exists to prevent.
            if (!anyFactor) {
                LOGF("[CAL] Revision %d announced without factors — ignored\n", revision);
                return false;
            }
            // Remember even a set that happened to equal the current values: the echo is
            // what tells the server "this revision is live", independent of the numbers.
            g_calRev = revision;
            changed = true;
        }

        if (changed) {
            LOGF("[CAL] Factor set applied (%s), rev=%d\n",
                 fromServer ? "server" : "local", g_calRev);
            _warnIfCalibrationInconsistent();
        }
        return changed;
    }

    int _extractInt(const String& json, const String& key, bool& found) {
        int pos = json.indexOf(key);
        if (pos < 0) { found = false; return 0; }
        found = true;
        pos += key.length();
        while (pos < (int)json.length() && json[pos] == ' ') pos++;
        if (pos + 3 <= (int)json.length() && json.substring(pos, pos + 4) == "true") return 1;
        if (pos + 4 <= (int)json.length() && json.substring(pos, pos + 5) == "false") return 0;
        String val;
        while (pos < (int)json.length() && json[pos] >= '0' && json[pos] <= '9')
            val += json[pos++];
        return val.length() > 0 ? val.toInt() : 0;
    }

    String _extractStr(const String& json, const String& key, bool& found) {
        int pos = json.indexOf(key);
        if (pos < 0) { found = false; return ""; }
        found = true;
        pos += key.length();
        while (pos < (int)json.length() && json[pos] == ' ') pos++;
        if (pos >= (int)json.length()) return "";
        if (json[pos] == '"') {
            pos++;
            String val;
            val.reserve(32);
            while (pos < (int)json.length() && json[pos] != '"') {
                if (json[pos] == '\\' && pos + 1 < (int)json.length()) pos++;
                val += json[pos++];
            }
            return val;
        }
        String val;
        val.reserve(16);
        while (pos < (int)json.length() && json[pos] != ',' && json[pos] != '}') {
            val += json[pos++];
        }
        if (val.length() > 0 && val.charAt(val.length() - 1) == '"') {
            val.remove(val.length() - 1);
        }
        return val;
    }

    float _extractFloat(const String& json, const String& key, bool& found) {
        int pos = json.indexOf(key);
        if (pos < 0) { found = false; return 0.0; }
        found = true;
        pos += key.length();
        while (pos < (int)json.length() && json[pos] == ' ') pos++;
        String val;
        bool dotFound = false;
        // Negative values are real: calibration offsets and the temperature trim are
        // signed. The old parser silently turned "-5.5" into 0.
        if (pos < (int)json.length() && (json[pos] == '-' || json[pos] == '+'))
            val += json[pos++];
        while (pos < (int)json.length()) {
            char c = json[pos];
            if ((c >= '0' && c <= '9') || (c == '.' && !dotFound)) {
                val += c;
                if (c == '.') dotFound = true;
                pos++;
            } else break;
        }
        return (val.length() > 0 && val != "-" && val != "+") ? val.toFloat() : 0.0;
    }
};

#endif
