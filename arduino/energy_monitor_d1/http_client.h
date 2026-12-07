#ifndef HTTP_CLIENT_H
#define HTTP_CLIENT_H

#include <Arduino.h>
#include <WiFi.h>
#include <WiFiClientSecure.h>
#include "global.h"

class HttpClient {
public:
    using LoopCallback = void(*)();

    HttpClient() : _loopCb(nullptr) {}

    void setLoopCallback(LoopCallback cb) { _loopCb = cb; }

    // POST data to API — returns true/false + response body for config parsing
    bool postData(const String& deviceId, const String& jsonPayload, String& responseBody, const String& apiKey = "") {
        responseBody = "";
        _lastStatus = 0;
        _lastError = "";
        // Parse URL into host + port + path
        String host, path;
        uint16_t port;
        if (!_parseUrl(API_BASE_URL, host, port, path)) {
            _lastStatus = -2;
            _lastError = "invalid API URL";
            LOGD("[HTTP] ERROR: Invalid API_BASE_URL: " + API_BASE_URL);
            return false;
        }
        path += API_ENDPOINT;
        path += "?deviceId=";
        path += deviceId;

        String fullUrl = API_BASE_URL + API_ENDPOINT + "?deviceId=" + deviceId;

        LOGD("");
        LOGD("========================================");
        LOGD("[HTTP] Sending energy data...");
        LOGD("[HTTP] URL: " + fullUrl);
        LOGD("[HTTP] Host: " + host + ":" + String(port));
        LOGD("[HTTP] Path: " + path);
        LOGD("[HTTP] Device: " + deviceId);
        LOGD("[HTTP] Payload: " + jsonPayload);
        LOGD("----------------------------------------");

        bool isSecure = API_BASE_URL.startsWith("https://");
        bool tlsVerified = !isSecure;   // plain HTTP: no TLS layer to validate
        WiFiClient *clientPtr = nullptr;
        WiFiClient plainClient;
        WiFiClientSecure secureClient;
        if (isSecure) {
            // Chain validation needs a sane clock (cert validity window). Until the
            // device clock is set — normally by the server's own response on the first
            // publish — fall back to an unvalidated socket, but never put a secret in it:
            // the key header and enrolment fields are withheld below.
            if (rtcManager.getEpoch() >= MIN_VALID_EPOCH) {
                secureClient.useBuiltinCACertBundle();
                tlsVerified = true;
            } else {
                secureClient.setInsecure();
                LOGD("[HTTP] Clock not set — TLS unverified, withholding credentials");
            }
            secureClient.setTimeout(1000);
            clientPtr = &secureClient;
        } else {
            plainClient.setTimeout(1000);
            clientPtr = &plainClient;
        }
        _lastTlsVerified = tlsVerified;
        WiFiClient &client = *clientPtr;

        // The connect() budget covers DNS + TCP connect. It must be generous (it used to
        // be 1500 ms, which a single 300-600 ms retransmit could blow past), but it does
        // NOT cover the TLS handshake - see below.
        //
        // Measured on the real link (2026-12-07, from a PC on the same WAN): 10% packet
        // loss and 198-1337 ms RTT (avg 349 ms) to the server. One lost DNS query costs
        // ~5 s by itself, and one lost SYN costs 1-3 s, so 8 s was aborting handshakes
        // that would have succeeded a second later. 12 s covers DNS + a retransmitted SYN
        // without making a truly dead endpoint hang for long (the publish watchdog still
        // releases the slot at 75 s).
        const int connectBudgetMs = isSecure ? 12000 : 4000;
        client.setNoDelay(true);

        // TLS handshake budget - the actual cause of the "publish stalls for 2-5 minutes"
        // reports, and the reason this number exists.
        //
        // arduino-esp32 (3.3.x, NetworkClientSecure) ships with handshake_timeout = 120000
        // ms, and ssl_starttls_handshake() only consults that clock when a read returns
        // MBEDTLS_ERR_SSL_WANT_READ. The socket is O_NONBLOCK during the handshake, so a
        // peer that completes the TCP handshake and then sends nothing (black-holed
        // ServerHello, a NAT/router that drops the TLS records, a server that is restarting
        // behind the load balancer) does not produce an error - it produces WANT_READ,
        // forever, until the 120 s clock expires.
        //
        // Meanwhile the main loop's watchdog releases the publish slot at 60 s and queues
        // the next payload, so one stalled handshake plus the queued retry kept the board
        // busy for 2-4 minutes with the RGB "publishing" chase on and nothing on the
        // server. setHandshakeTimeout() takes SECONDS; 15 s is ~4x the worst healthy
        // handshake measured from a PC on the same WAN (4.0 s) and still bounds a bad one
        // to a quarter of a minute instead of two. With ~350 ms RTT and 10% loss, a full
        // handshake needs ~4 round trips; a single retransmit adds 1-3 s, so 10 s was
        // cutting off handshakes that were merely slow, not dead.
        if (isSecure) secureClient.setHandshakeTimeout(15);

        const unsigned long tConnect0 = millis();
        if (!client.connect(host.c_str(), port, connectBudgetMs)) {
            const unsigned long connectMs = millis() - tConnect0;
            _lastStatus = -1;
            _lastError = "connect failed";
            LOGF("[HTTP] ERROR: Connection FAILED after %lums (budget %d ms, wifi %d dBm, heap %u)\n",
                 connectMs, connectBudgetMs, WiFi.RSSI(), ESP.getFreeHeap());
            LOGD("========================================");
            return false;
        }
        const unsigned long connectMs = millis() - tConnect0;
        yield();
        // This method now runs inside the publish task (see the .ino), so the main loop
        // keeps drawing the OLED, blinking the RGB LED, reading the PZEMs and serving the
        // local page for the whole exchange. The optional callback is therefore unused in
        // this build; it stays for callers that post from the main loop.
        if (_loopCb) _loopCb();

        // Build HTTP POST request
        String request;
        request += "POST " + path + " HTTP/1.1\r\n";
        request += "Host: " + host + ":" + String(port) + "\r\n";
        request += "Content-Type: application/json\r\n";
        if (apiKey.length() > 0) {
            if (!isValidApiKeyString(apiKey)) {
                // Defence in depth: config_manager already rejects such keys, but a
                // CR/LF here would allow injecting extra request lines.
                _lastStatus = -3;
                _lastError = "api key rejected locally";
                LOGD("[HTTP] ERROR: API key contains illegal characters — request aborted");
                client.stop();
                return false;
            }
            if (tlsVerified) {
                request += "X-Api-Key: " + apiKey + "\r\n";
            }
            // else: unvalidated TLS. The 401 that follows carries serverTime, which
            // sets the clock; the next publish sends the key over a validated channel.
        }
        request += "Content-Length: " + String(jsonPayload.length()) + "\r\n";
        request += "Connection: close\r\n";
        request += "\r\n";
        request += jsonPayload;

        // Send
        const unsigned long tSend0 = millis();
        size_t sent = client.print(request);
        const unsigned long sendMs = millis() - tSend0;
        LOGF("[HTTP] Sent %u of %u bytes in %lums\n",
             (unsigned)sent, (unsigned)request.length(), sendMs);
        if (sent != request.length()) {
            // A short write means the request never fully left the board. Waiting 12 s for
            // a reply that cannot come is exactly what makes a broken socket look like a
            // multi-minute stall, so fail here instead.
            client.stop();
            _lastStatus = -4;
            _lastError = "short write (" + String((unsigned)sent) + "/" +
                         String((unsigned)request.length()) + ")";
            LOGF("[HTTP] ERROR: short write after %lums\n", sendMs);
            LOGD("========================================");
            return false;
        }

        // Read response
        String raw;
        raw.reserve(MAX_HTTP_RESPONSE);
        // Response window. 5 s was measured against the real server and is simply too
        // short: the request itself can take ~2 s to leave a congested Wi-Fi link, and the
        // server's TLS record + JSON reply adds another round trip. Every millisecond over
        // 5 s turned into "HTTP 0 / no response" even though the request had been accepted
        // (the server logged the publish). The wait is harmless now: it blocks only this
        // task, never the display, the LEDs, the PZEM reads or the local page.
        //
        // The loop stops as soon as the body announced by Content-Length is complete, so
        // the 12 s is a ceiling, not a fixed wait: a server that keeps the socket open
        // (keep-alive) no longer costs a full window on every publish.
        const unsigned long tResp0 = millis();
        unsigned long timeout = tResp0 + 12000;
        long firstByteMs = -1;
        int  headerEnd = -1;
        int  expectedBody = -1;
        while (client.connected() && millis() < timeout) {
            if (_loopCb) _loopCb();
            while (client.available()) {
                if (raw.length() >= MAX_HTTP_RESPONSE) break;
                char c = client.read();
                if (firstByteMs < 0) firstByteMs = (long)(millis() - tResp0);
                raw += c;
            }
            if (headerEnd < 0) {
                int e = raw.indexOf("\r\n\r\n");
                if (e >= 0) {
                    headerEnd = e;
                    expectedBody = _contentLength(raw, e);
                }
            }
            if (headerEnd >= 0 && expectedBody >= 0 &&
                (int)raw.length() - (headerEnd + 4) >= expectedBody) {
                break;   // complete response
            }
            delay(1);
        }
        // Drain any remaining data (client may have disconnected but data is buffered)
        unsigned long drainStart = millis();
        while (client.available() && millis() - drainStart < 200) {
            if (raw.length() >= MAX_HTTP_RESPONSE) break;
            char c = client.read();
            if (firstByteMs < 0) firstByteMs = (long)(millis() - tResp0);
            raw += c;
        }
        client.stop();
        const unsigned long totalMs = millis() - tConnect0;

        // One line that answers "where did the time go" without reading five others:
        // connect covers DNS + TCP + TLS, send is the request write, firstByte is the
        // wait for the first reply byte, total is the whole attempt.
        LOGF("[HTTP] Timing: connect=%lums send=%lums firstByte=%ldms total=%lums\n",
             connectMs, sendMs, firstByteMs, totalMs);

        // Extract status code
        int statusCode = 0;
        if (raw.length() >= 12) {
            String statusStr = raw.substring(9, 12);
            statusCode = statusStr.toInt();
        }

        LOGD("----------------------------------------");
        LOGD("[HTTP] Response received:");
        if (raw.length() > 0) {
            int eol = raw.indexOf('\r');
            if (eol > 0) {
                LOGD("[HTTP] " + raw.substring(0, eol));
            }
            int bodyStart = raw.indexOf("\r\n\r\n");
            if (bodyStart > 0) {
                responseBody = raw.substring(bodyStart + 4);
                responseBody.trim();
                if (responseBody.length() > 0) {
                    LOGD("[HTTP] Body: " + responseBody);
                }
            }
        } else {
            LOGD("[HTTP] (empty response)");
        }

        bool ok = (statusCode >= 200 && statusCode < 300);
        _lastStatus = statusCode;
        if (ok) {
            _lastError = "";
            LOGF("[HTTP] SUCCESS (HTTP %d)\n", statusCode);
        } else {
            // Carry the server's own reason ("missing_api_key", "device_inactive", …)
            // so the device page shows a fixable cause, not just a code.
            String why = _shortError(responseBody);
            _lastError = (statusCode > 0) ? ("HTTP " + String(statusCode)) : "no response";
            if (why.length() > 0) _lastError += ": " + why;
            LOGF("[HTTP] FAILED (HTTP %d)\n", statusCode);
        }
        LOGD("========================================");
        return ok;
    }

private:
    LoopCallback _loopCb;
    bool _lastTlsVerified = false;

    /// Content-Length of the response whose header block ends at `headerEnd`.
    /// -1 when absent (chunked / no body), in which case the read loop waits for the
    /// server to close, exactly as before.
    static int _contentLength(const String& raw, int headerEnd) {
        String h = raw.substring(0, headerEnd);
        h.toLowerCase();
        int p = h.indexOf("content-length:");
        if (p < 0) return -1;
        p += 15;
        long v = 0;
        bool any = false;
        while (p < (int)h.length() && h[p] >= '0' && h[p] <= '9') {
            v = v * 10 + (h[p] - '0');
            any = true;
            p++;
            if (v > MAX_HTTP_RESPONSE) break;
        }
        return any ? (int)v : -1;
    }

    // Reads the first `"key":"value"` from a small JSON body. Used only for error
    // reporting, so it never needs to be a real parser.
    static String _jsonField(const String& body, const char* key) {
        int p = body.indexOf(key);
        if (p < 0) return "";
        p += strlen(key);
        int e = body.indexOf('"', p);
        if (e < 0) return "";
        String v = body.substring(p, e);
        if (v.length() > 48) v = v.substring(0, 48);
        return v;
    }

    static String _shortError(const String& body) {
        // Prefer the machine-readable code: it is what the panel and the serial log
        // search for (missing_api_key, invalid_api_key, enrollment_rejected, …).
        String code = _jsonField(body, "\"code\":\"");
        String err  = _jsonField(body, "\"error\":\"");
        if (code.length() > 0 && err.length() > 0) return code + " - " + err;
        if (code.length() > 0) return code;
        return err;
    }

    // Last publish outcome. Negative = the request never produced an HTTP reply.
    // Surfaced on the device page so "server offline" always comes with a reason
    // (connect failed / HTTP 401 / no response) instead of staying a mystery.
    int    _lastStatus = 0;
    String _lastError;

public:
    // True when the last request went over a channel whose certificate chain was
    // validated. False for a plain-HTTP URL or while the clock is unknown.
    bool lastTlsVerified() const { return _lastTlsVerified; }

    /// HTTP status of the last publish (0 = none yet, negative = transport error).
    int lastStatus() const { return _lastStatus; }
    /// Short reason for the last failure; empty after a successful publish.
    String lastError() const { return _lastError; }

private:

    // Parse URL into host + port + path
    // eg: "http://192.168.1.100:5103" -> host="192.168.1.100", port=5103, path=""
    // eg: "https://example.com/api" -> host="example.com", port=443, path="/api"
    bool _parseUrl(const String& url, String& host, uint16_t& port, String& path) {
        String remaining = url;

        // Remove protocol
        bool isSecure = false;
        if (remaining.startsWith("https://")) {
            isSecure = true;
            remaining = remaining.substring(8);
        } else if (remaining.startsWith("http://")) {
            remaining = remaining.substring(7);
        } else {
            return false; // Invalid protocol
        }

        // Split host from path
        int slashIdx = remaining.indexOf('/');
        String hostPart;
        if (slashIdx >= 0) {
            hostPart = remaining.substring(0, slashIdx);
            path = remaining.substring(slashIdx);
        } else {
            hostPart = remaining;
            path = "";
        }

        // Split port from host
        int colonIdx = hostPart.indexOf(':');
        if (colonIdx >= 0) {
            host = hostPart.substring(0, colonIdx);
            port = (uint16_t)hostPart.substring(colonIdx + 1).toInt();
        } else {
            host = hostPart;
            port = isSecure ? 443 : 80;
        }

        return host.length() > 0;
    }
};

#endif
