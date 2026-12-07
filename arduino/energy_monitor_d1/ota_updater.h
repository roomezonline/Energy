#ifndef OTA_UPDATER_H
#define OTA_UPDATER_H

#include <Arduino.h>
#include <WiFi.h>
#include <HTTPClient.h>
#include <HTTPUpdate.h>
#include <Update.h>
#include <WiFiClientSecure.h>
#include <Preferences.h>
#include <mbedtls/sha256.h>
#include "global.h"
#include "oled_display.h"

// Firmware updater with three entry points, all on ONE address (the .NET panel's
// firmware folder - see the OTA block in global.h):
//
//   1. Boot check — asks <OTA_VERSION_URL> once at start-up and installs the stable image
//      if the string is newer. This is what brings old meters (that predate the
//      server-driven command) onto this firmware.
//
//   2. Server command — the .NET panel queues a job; the next publish response carries
//      { jobId, target, url, sha256, size }. The device downloads it, reboots, and reports
//      "success" after start-up. The report is written to NVS *before* rebooting so the
//      outcome survives the restart even if the reboot is immediate. The url must stay
//      inside the firmware folder (see isOwnChannel).
//
//   3. Local upload — the operator picks any .bin on the device's own page (server mode,
//      192.168.4.1) and the bytes are streamed straight into the OTA partition. No
//      internet needed.
//
// The folder is shared by every meter, so the file name cannot identify the board. Both
// download paths and the local upload scan the image bytes for HW_TAG and abort when the
// tag is missing: a classic-board image cannot be installed here even by mistake.
//
// A mismatch between the activated version.txt and the version compiled into the image
// would otherwise cause an endless re-flash loop at boot, so the last boot target is
// remembered and skipped for 24 hours.
class OTAUpdater {
public:
    /// Scans one streamed chunk for HW_TAG. Never buffers the image: only a small rolling
    /// window plus the carry of the previous chunk is kept, so this is safe for a 1.4 MB
    /// file on a device with ~150 KB of free heap.
    bool _scanTagChunk(const uint8_t* data, size_t len) {
        if (_tagSeen) return true;

        const char* tag = HW_TAG;
        const size_t tagLen = strlen(tag);
        if (tagLen == 0) { _tagSeen = true; return true; }
        if (tagLen + 1 > sizeof(_tagCarry)) { _tagSeen = true; return true; }  // cannot happen

        char win[24];
        size_t w = _tagCarryLen;
        if (w >= tagLen) w = tagLen - 1;
        memcpy(win, _tagCarry, w);

        for (size_t i = 0; i < len; i++) {
            if (w == tagLen) {
                memmove(win, win + 1, tagLen - 1);
                w = tagLen - 1;
            }
            win[w++] = (char)data[i];
            if (w == tagLen && memcmp(win, tag, tagLen) == 0) {
                _tagSeen = true;
                _tagCarryLen = 0;
                return true;
            }
        }

        const size_t keep = tagLen - 1;
        memcpy(_tagCarry, win + (w > keep ? w - keep : 0), w > keep ? keep : w);
        _tagCarryLen = w > keep ? keep : w;
        return false;
    }

    /// True when `url` points into the one OTA folder this firmware is built against.
    /// The server publishes a single channel, so a command that points anywhere else
    /// (a different host, an arbitrary URL) is refused instead of downloaded.
    static bool isOwnChannel(const String& url) {
        const String base = String(OTA_UPDATE_URL);
        if (url.startsWith(base)) return true;
        const String absolute = String(OTA_UPDATE_SERVER) + base;
        return url.startsWith(absolute);
    }

    void begin() {
        _lastCheck = 0;
        _loadPersisted();
        LOGD("[OTA] Firmware version: " CURRENT_VERSION);
    }

    void setDisplay(OledDisplay* disp) { _display = disp; }

    /// Periodic fallback check (once a day) while the device is running.
    void loop() {
        if (_updateInProgress) return;
        unsigned long now = millis();
        if (now - _lastCheck < OTA_CHECK_INTERVAL_MS) return;
        _lastCheck = now;
        checkAndUpdate(false);
    }

    /// True when the server offers a NEWER version than the one running now.
    bool checkForUpdates() {
        if (WiFi.status() != WL_CONNECTED) {
            LOGD("[OTA] No WiFi — skipping update check");
            return false;
        }

        HTTPClient http;
        String versionUrl = String(OTA_UPDATE_SERVER) + String(OTA_VERSION_URL);
        http.begin(versionUrl);
        http.setTimeout(5000);
        int httpCode = http.GET();

        if (httpCode == HTTP_CODE_OK) {
            String newVersion = http.getString();
            newVersion.trim();
            http.end();

            LOGF("[OTA] Current: %s  Server: %s\n", CURRENT_VERSION, newVersion.c_str());

            // Never go backwards. The stable version.txt can lag behind a device that was
            // flashed over USB; comparing for "different" made every boot downgrade it.
            int cmp = (newVersion.length() > 0) ? compareVersions(newVersion, CURRENT_VERSION) : 0;
            if (cmp > 0) {
                _newVersion = newVersion;
                return true;
            }
            if (cmp < 0) {
                LOGF("[OTA] Server offers %s, older than %s — downgrade refused\n",
                     newVersion.c_str(), CURRENT_VERSION);
                _newVersion = "";
                return false;
            }
            LOGD("[OTA] Firmware is up to date");
            return false;
        }
        LOGF("[OTA] Version check failed (HTTP %d)\n", httpCode);
        http.end();
        return false;
    }

    /// Download and flash a URL. Returns true when the image was applied and the board is
    /// about to restart. Blocking (30–90 s), so it runs from the main loop between publishes.
    ///
    /// <paramref name="expectedSha256"/> is mandatory: the image is hashed *while* it is
    /// written to the inactive OTA slot, and the boot partition is only switched after the
    /// digest matches. A corrupt or truncated download therefore never becomes bootable — the
    /// old firmware keeps running and the job is reported as failed.
    bool performUpdate(const String& url, const String& version, const String& jobId,
                       const String& expectedSha256 = "") {
        if (WiFi.status() != WL_CONNECTED) {
            _setReport(jobId, "failed", "no wifi");
            return false;
        }
        if (_updateInProgress) return false;

        String expected = expectedSha256;
        expected.trim();
        if (expected.length() != 64) {
            // Fail closed: an unchecked image is worse than a failed update, because a bad
            // write can leave a board that no longer boots.
            LOGF("[OTA] Refusing %s: server did not provide a sha256\n", url.c_str());
            _setReport(jobId, "failed", "no sha256 from server");
            return false;
        }

        _updateInProgress = true;
        _jobId = jobId;
        _newVersion = version;
        _setReport(jobId, "downloading", "");

        LOGF("[OTA] Starting firmware download: %s\n", url.c_str());
        if (_display) _display->showOtaStart(version);

        String fullUrl = url;
        if (!fullUrl.startsWith("http")) fullUrl = String(OTA_UPDATE_SERVER) + url;

        String error;
        bool ok = _streamToFlash(fullUrl, expected, error);
        _updateInProgress = false;

        if (!ok) {
            LOGF("[OTA] Update failed: %s\n", error.c_str());
            _setReport(jobId, "failed", error);
            if (_display) _display->showOtaError(error);
            delay(3000);
            return false;
        }

        LOGD("[OTA] Image verified (sha256) — rebooting...");
        // The report lives in NVS: the first publish after the restart tells the
        // server which job finished, and the version field proves it.
        _setReport(jobId, "success", "");
        _rememberJob(jobId);
        if (_display) _display->showOtaDone();
        delay(2500);
        ESP.restart();
        return true;
    }

    /// Streams the image into the inactive OTA slot, hashing every byte. The partition is
    /// only marked bootable (Update.end) after the digest matches, so an aborted download
    /// leaves the running firmware untouched.
    bool _streamToFlash(const String& fullUrl, const String& expectedSha256, String& error) {
        WiFiClientSecure client;
        bool clockOk = getCurrentTime() >= MIN_VALID_EPOCH;
        if (fullUrl.startsWith("https://")) {
            if (clockOk) {
                client.useBuiltinCACertBundle();
            } else {
                // A certificate is only valid inside its date window; without a clock the
                // chain cannot be checked. The sha256 from the server command is still
                // enforced, and the command itself only arrives over an authenticated publish.
                client.setInsecure();
                LOGD("[OTA] Clock not set - TLS unverified, sha256 still enforced");
            }
        }

        HTTPClient http;
        http.setTimeout(20000);
        http.setReuse(false);
        if (!http.begin(client, fullUrl)) {
            error = "http begin failed";
            return false;
        }

        int code = http.GET();
        if (code != HTTP_CODE_OK) {
            error = "HTTP " + String(code);
            http.end();
            return false;
        }

        int remaining = http.getSize();
        if (remaining <= 0) {
            // A chunked image has no declared length; refusing is safer than writing an
            // unknown amount into the OTA slot.
            error = "image size unknown";
            http.end();
            return false;
        }

        if (!Update.begin((size_t)remaining, U_FLASH)) {
            error = String("begin: ") + Update.errorString();
            http.end();
            return false;
        }

        mbedtls_sha256_context sha;
        mbedtls_sha256_init(&sha);
        mbedtls_sha256_starts(&sha, 0);

        // Board check on the actual bytes: the image must carry this board's HW_TAG.
        // The channel is shared by every meter, so the file name and the version cannot
        // tell the two board types apart - the compiled tag can.
        _tagSeen = false;
        _tagCarryLen = 0;

        uint8_t buf[1024];
        int written = 0;
        unsigned long lastData = millis();
        bool failed = false;

        WiFiClient* stream = http.getStreamPtr();
        while (remaining > 0) {
            size_t available = stream->available();
            if (available == 0) {
                if (!http.connected() || millis() - lastData > 30000UL) {
                    error = "download stalled";
                    failed = true;
                    break;
                }
                delay(2);
                continue;
            }

            size_t want = available < sizeof(buf) ? available : sizeof(buf);
            int n = stream->readBytes(buf, want);
            if (n <= 0) {
                error = "stream read failed";
                failed = true;
                break;
            }
            lastData = millis();

            mbedtls_sha256_update(&sha, buf, n);
            _scanTagChunk(buf, (size_t)n);
            if (Update.write(buf, n) != (size_t)n) {
                error = String("flash write: ") + Update.errorString();
                failed = true;
                break;
            }

            written += n;
            remaining -= n;
            if (_display && millis() - _lastProgressDisp > 250) {
                _lastProgressDisp = millis();
                int pct = (written * 100) / (written + remaining);
                _display->showOtaProgress(pct, "Downloading...");
            }
        }

        http.end();

        uint8_t digest[32];
        mbedtls_sha256_finish(&sha, digest);
        mbedtls_sha256_free(&sha);

        if (failed) {
            Update.abort();
            return false;
        }

        // Wrong board: the bytes are in the inactive slot but it is never marked
        // bootable, so the running firmware is untouched.
        if (!_tagSeen) {
            Update.abort();
            error = String("not a ") + BOARD_NAME + " image (no " HW_TAG " tag)";
            LOGF("[OTA] Image rejected: %s\n", error.c_str());
            return false;
        }

        String actual;
        actual.reserve(64);
        for (int i = 0; i < 32; i++) {
            char hex[3];
            snprintf(hex, sizeof(hex), "%02x", digest[i]);
            actual += hex;
        }

        if (!actual.equalsIgnoreCase(expectedSha256)) {
            // The bytes are in the inactive slot but it is NOT marked bootable, so the
            // running application is unaffected.
            Update.abort();
            error = "sha256 mismatch";
            LOGF("[OTA] sha256 mismatch: expected %s got %s\n",
                 expectedSha256.c_str(), actual.c_str());
            return false;
        }

        if (!Update.end()) {
            error = String("end: ") + Update.errorString();
            Update.abort();
            return false;
        }

        LOGD("[OTA] Flash written and verified");
        return true;
    }

    // ── Local upload (device page, no internet) ──────────────────────────────
    //
    // The operator picks a .bin on 192.168.4.1. The HTTP layer streams the body here
    // chunk by chunk, so a 1.4 MB image never has to fit in RAM. Nothing is committed
    // until endLocalUpdate(): the stream is scanned for this board's hardware tag, and
    // a file that does not contain it (i.e. the classic board's image) is aborted.

    bool beginLocalUpdate(size_t size, String& error) {
        if (_updateInProgress) { error = "an update is already in progress"; return false; }
        if (size < 4096)       { error = "file is too small to be a firmware image"; return false; }

        _tagSeen = false;
        _tagCarryLen = 0;

        if (!Update.begin(size, U_FLASH)) {
            error = String("Update.begin: ") + Update.errorString();
            return false;
        }
        _updateInProgress = true;
        _localActive = true;
        LOGF("[OTA] Local upload started: %u bytes\n", (unsigned)size);
        return true;
    }

    bool writeLocal(const uint8_t* data, size_t len) {
        if (!_localActive) return false;

        _scanTagChunk(data, len);

        if (Update.write((uint8_t*)data, len) != len) {
            LOGF("[OTA] Local write failed: %s\n", Update.errorString());
            return false;
        }
        return true;
    }

    /// Commits the image. Returns false (and aborts) when the file is not this board's.
    bool endLocalUpdate(String& error) {
        if (!_localActive) { error = "no upload in progress"; return false; }

        if (!_tagSeen) {
            Update.abort();
            _localActive = false;
            _updateInProgress = false;
            error = String("this file is not a ") + BOARD_NAME + " image (no " HW_TAG " tag)";
            LOGD("[OTA] Local upload rejected: wrong board");
            return false;
        }
        if (!Update.end(true)) {
            error = String("Update.end: ") + Update.errorString();
            Update.abort();
            _localActive = false;
            _updateInProgress = false;
            return false;
        }
        _localActive = false;
        _updateInProgress = false;
        LOGD("[OTA] Local upload flashed and verified");
        return true;
    }

    void abortLocalUpdate() {
        if (!_localActive) return;
        Update.abort();
        _localActive = false;
        _updateInProgress = false;
        LOGD("[OTA] Local upload aborted");
    }

    /// Applies a command from the publish response. Ignores duplicates of the job already
    /// handled, so a retried response cannot flash the device twice.
    bool applyServerCommand(const String& url, const String& version, const String& jobId,
                            const String& sha256 = "") {
        if (jobId.length() == 0 || url.length() == 0) return false;
        if (_updateInProgress) return false;
        if (jobId == _lastJobId) {
            LOGD("[OTA] Duplicate command ignored");
            return false;
        }
        // Same rule as the automatic check: an update must move the firmware forward.
        // A stale/rolled-back target on the server can otherwise downgrade a meter that
        // was flashed over USB, and the next report would then look like a regression.
        int cmp = compareVersions(version, CURRENT_VERSION);
        if (cmp <= 0) {
            LOGF("[OTA] Server target %s is not newer than %s — refusing (job %s)\n",
                 version.c_str(), CURRENT_VERSION, jobId.c_str());
            // Tell the server right away instead of letting the job time out.
            _setReport(jobId, "failed", "target version is not newer than the running firmware");
            return false;
        }
        // Single channel guard: the command's url must stay inside the one OTA folder
        // (OTA_UPDATE_URL). Anything else - another host, an arbitrary path - is refused
        // and reported instead of downloaded. The board check itself is done on the
        // image bytes in _streamToFlash, because the folder is shared by every meter.
        if (!isOwnChannel(url)) {
            LOGF("[OTA] Refusing %s: outside the OTA folder (job %s)\n", url.c_str(), jobId.c_str());
            _setReport(jobId, "failed", "update url is outside the firmware folder");
            return false;
        }
        LOGF("[OTA] Server command: job=%s target=%s\n", jobId.c_str(), version.c_str());
        return performUpdate(url, version, jobId, sha256);
    }

    /// Returns true when an image was actually fetched (successful or not), so the caller
    /// never claims "up to date" after a failed download.
    bool checkAndUpdate(bool bootCheck) {
        if (!checkForUpdates()) return false;

        if (bootCheck && _newVersion == _lastBootTarget && _bootAttempted) {
            // This target was already flashed once and the running image still does not
            // report it — most likely the wrong .bin was uploaded under that version.
            // Flashing again at every boot would loop forever, so skip it here. The
            // daily loop() check still retries without rebooting, and activating a
            // corrected file clears the flag on the next start-up.
            LOGF("[OTA] Boot target %s already attempted once; image reports %s — skipping to avoid a loop\n",
                 _lastBootTarget.c_str(), CURRENT_VERSION);
            return false;
        }

        if (bootCheck) {
            _lastBootTarget = _newVersion;
            _bootAttempted = true;
            _persistBootTarget();
        }

        LOGD("[OTA] New version found, downloading...");
        String binUrl = String(OTA_UPDATE_URL) + String(OTA_FIRMWARE_FILENAME);
        String sha = _fetchExpectedSha(binUrl);
        if (sha.length() != 64) {
            // The boot-check path has no server command carrying a digest, so the hash is
            // read from "<image>.sha256" next to the file. Without it, refuse: an
            // unverifiable image can leave a board that no longer boots.
            LOGD("[OTA] No sha256 beside the image - refusing the boot-check update");
            return false;
        }
        performUpdate(binUrl, _newVersion, "", sha);
        return true;
    }

    bool isUpdateInProgress() const { return _updateInProgress; }
    String getNewVersion() const { return _newVersion; }
    static String currentVersion() { return String(CURRENT_VERSION); }

    /// Compares two dotted versions numerically ("8.10" > "8.4", "8.4" == "8.4.0").
    /// Returns -1 when a < b, 0 when equal, 1 when a > b. A leading "v" is ignored.
    static int compareVersions(const String& aIn, const String& bIn) {
        String a = aIn, b = bIn;
        a.trim();
        b.trim();
        if (a.length() && (a[0] == 'v' || a[0] == 'V')) a = a.substring(1);
        if (b.length() && (b[0] == 'v' || b[0] == 'V')) b = b.substring(1);

        int pa = 0, pb = 0;
        while (pa < (int)a.length() || pb < (int)b.length()) {
            long va = 0, vb = 0;
            _nextVersionPart(a, pa, va);
            _nextVersionPart(b, pb, vb);
            if (va != vb) return va < vb ? -1 : 1;
        }
        return 0;
    }

    void triggerCheck() {
        _lastCheck = 0;
    }

    void forceCheckNow() {
        checkAndUpdate(false);
    }

    // ---- Report handshake -------------------------------------------------------
    /// Outcome waiting to be sent to the server (filled from NVS at boot).
    bool hasReport() const { return _reportStatus.length() > 0 && _reportJobId.length() > 0; }
    String reportJobId() const { return _reportJobId; }
    String reportStatus() const { return _reportStatus == "downloading" ? String() : _reportStatus; }
    String reportError() const { return _sanitise(_reportError); }

    /// Called after a publish has definitely reached the server.
    void clearReport() {
        _reportJobId = "";
        _reportStatus = "";
        _reportError = "";
        Preferences p;
        if (p.begin("otareport", false)) {
            p.remove("job");
            p.remove("status");
            p.remove("err");
            p.end();
        }
    }

private:
    /// Reads "<image>.sha256" (a bare digest or the two-column `sha256sum` output).
    /// Returns an empty string when it cannot be read or is not a SHA-256 digest.
    String _fetchExpectedSha(const String& path) {
        String url = path;
        if (!url.startsWith("http")) url = String(OTA_UPDATE_SERVER) + url;
        url += ".sha256";

        WiFiClientSecure client;
        if (url.startsWith("https://")) {
            if (getCurrentTime() >= MIN_VALID_EPOCH) client.useBuiltinCACertBundle();
            else client.setInsecure();
        }

        HTTPClient http;
        http.setTimeout(8000);
        if (!http.begin(client, url)) return String();
        int code = http.GET();
        if (code != HTTP_CODE_OK) {
            http.end();
            return String();
        }

        String body = http.getString();
        http.end();
        body.trim();
        int space = body.indexOf(' ');
        if (space > 0) body = body.substring(0, space);
        body.trim();
        body.toLowerCase();
        if (body.length() != 64) return String();

        for (size_t i = 0; i < body.length(); i++) {
            char c = body[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return String();
        }
        return body;
    }

    // Reads the next numeric part of a version string ("8.4.1" -> 8, 4, 1) and advances
    // pos. Anything that is not a digit (dots, dashes, a trailing "beta") is skipped and
    // counts as 0, so "8.4-beta" still compares equal to "8.4".
    static void _nextVersionPart(const String& s, int& pos, long& value) {
        value = 0;
        while (pos < (int)s.length() && (s[pos] < '0' || s[pos] > '9')) pos++;
        while (pos < (int)s.length() && s[pos] >= '0' && s[pos] <= '9') {
            value = value * 10 + (s[pos] - '0');
            pos++;
        }
    }

    unsigned long _lastCheck = 0;
    unsigned long _lastProgressDisp = 0;
    bool _updateInProgress = false;
    String _newVersion;
    String _jobId;
    OledDisplay* _display = nullptr;

    // Image check shared by the download path and the local upload: the board is
    // recognised by the HW_TAG string literal inside the compiled image, not by the
    // file name, the folder or the version. Carry keeps the tail of the previous chunk
    // so a tag split across two chunks is still found.
    bool   _localActive = false;
    bool   _tagSeen = false;
    char   _tagCarry[24] = { 0 };
    size_t _tagCarryLen = 0;

    // Last server job actually handled (persisted, so a retried command after a restart
    // is not re-flashed).
    String _lastJobId;

    // Boot-check loop guard: which version was already installed from version.txt, and
    // whether that install was already attempted (persisted across restarts).
    String _lastBootTarget;
    bool _bootAttempted = false;

    // Pending outcome for the server.
    String _reportJobId;
    String _reportStatus;
    String _reportError;

    String _sanitise(const String& s) const {
        String out;
        out.reserve(s.length());
        for (size_t i = 0; i < s.length() && out.length() < 120; i++) {
            char c = s[i];
            if (c == '"' || c == '\\') continue;
            if (c < 0x20) continue;
            out += c;
        }
        return out;
    }

    void _setReport(const String& jobId, const String& status, const String& error) {
        _reportJobId = jobId;
        _reportStatus = status;
        _reportError = _sanitise(error);

        // A boot-check update has no server job behind it, so there is nothing to
        // settle: keep the state in RAM only and never leave a stale NVS report.
        if (jobId.length() == 0) return;

        Preferences p;
        if (p.begin("otareport", false)) {
            p.putString("job", _reportJobId);
            p.putString("status", _reportStatus);
            p.putString("err", _reportError);
            p.end();
        }
    }

    void _rememberJob(const String& jobId) {
        _lastJobId = jobId;
        Preferences p;
        if (p.begin("otameta", false)) {
            p.putString("lastJob", _lastJobId);
            p.end();
        }
    }

    void _persistBootTarget() {
        Preferences p;
        if (p.begin("otameta", false)) {
            p.putString("bootTarget", _lastBootTarget);
            p.putBool("bootAttempted", _bootAttempted);
            p.end();
        }
    }

    void _loadPersisted() {
        Preferences p;
        if (p.begin("otameta", true)) {
            _lastJobId = p.getString("lastJob", "");
            _lastBootTarget = p.getString("bootTarget", "");
            _bootAttempted = p.getBool("bootAttempted", false);
            p.end();
        }

        // A successful install (the running image now reports the target) clears the
        // guard, so the same version can be attempted again if it is re-activated later.
        if (_lastBootTarget.length() > 0 && _lastBootTarget == String(CURRENT_VERSION))
            _bootAttempted = false;
        if (p.begin("otareport", true)) {
            _reportJobId = p.getString("job", "");
            _reportStatus = p.getString("status", "");
            _reportError = p.getString("err", "");
            p.end();
        }

        // "downloading" only lives in RAM while the flash is running. Finding it after a
        // restart means the board died mid-download, so the update really did fail and
        // the operator must hear about it instead of waiting forever.
        if (_reportStatus == "downloading") {
            _reportStatus = "failed";
            if (_reportError.length() == 0) _reportError = "update interrupted by restart";
        }
        if (_lastJobId.length() > 0) LOGF("[OTA] Last handled job: %s\n", _lastJobId.c_str());
        if (_reportStatus.length() > 0) LOGF("[OTA] Pending report: %s / %s\n", _reportJobId.c_str(), _reportStatus.c_str());
    }
};

#endif
