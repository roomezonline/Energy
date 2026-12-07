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

        if (!client.connect(host.c_str(), port, 1500)) {
            _lastStatus = -1;
            _lastError = "connect failed";
            LOGD("[HTTP] ERROR: Connection FAILED!");
            LOGD("========================================");
            return false;
        }
        yield();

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
        size_t sent = client.print(request);
        LOGF("[HTTP] Sent %d bytes\n", sent);

        // Read response
        String raw;
        raw.reserve(MAX_HTTP_RESPONSE);
        unsigned long timeout = millis() + 5000;
        while (client.connected() && millis() < timeout) {
            if (_loopCb) _loopCb();
            while (client.available()) {
                if (raw.length() >= MAX_HTTP_RESPONSE) break;
                char c = client.read();
                raw += c;
            }
            delay(1);
        }
        // Drain any remaining data (client may have disconnected but data is buffered)
        unsigned long drainStart = millis();
        while (client.available() && millis() - drainStart < 200) {
            if (raw.length() >= MAX_HTTP_RESPONSE) break;
            char c = client.read();
            raw += c;
        }
        client.stop();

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
