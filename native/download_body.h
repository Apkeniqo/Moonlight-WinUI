// download_body.h - pure HTTP response framing / incremental body decoder for pairtls downloads.
// No socket, TLS, OpenSSL or configuration dependencies. The deterministic regression
// lives in tools/FileTransferTests/Native/download_body_tests.cpp and includes this header.
#pragma once

#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <string>

namespace ftbody
{
    enum class FramingMode
    {
        CloseDelimited,
        ContentLength,
        Chunked,
    };

    struct Framing
    {
        FramingMode mode = FramingMode::CloseDelimited;
        unsigned long long contentLength = 0;
    };

    inline bool AsciiEqualsIgnoreCase(const std::string& value, const char* lowerAscii)
    {
        size_t n = 0;
        while (lowerAscii[n] != '\0') ++n;
        if (value.size() != n) return false;
        for (size_t i = 0; i < n; ++i)
        {
            char c = value[i];
            if (c >= 'A' && c <= 'Z') c = (char)(c - 'A' + 'a');
            if (c != lowerAscii[i]) return false;
        }
        return true;
    }

    inline std::string TrimOws(const std::string& value)
    {
        size_t begin = 0;
        size_t end = value.size();
        while (begin < end && (value[begin] == ' ' || value[begin] == '\t')) ++begin;
        while (end > begin && (value[end - 1] == ' ' || value[end - 1] == '\t')) --end;
        return value.substr(begin, end - begin);
    }

    inline size_t MinSize(size_t a, size_t b) { return a < b ? a : b; }

    inline bool ParseDecimal(const std::string& text, unsigned long long& out)
    {
        if (text.empty()) return false;
        unsigned long long v = 0;
        const unsigned long long maxValue = ~0ULL;
        for (char c : text)
        {
            if (c < '0' || c > '9') return false;
            const unsigned long long d = (unsigned long long)(c - '0');
            if (v > (maxValue - d) / 10ULL) return false;
            v = v * 10ULL + d;
        }
        out = v;
        return true;
    }

    // Parses the header block (status line + header fields, without the final empty line).
    // Header names and transfer-coding tokens are ASCII case-insensitive. Transfer-Encoding,
    // when present, overrides Content-Length as required for response framing.
    inline bool ParseResponseFraming(const std::string& headerBlock, Framing& framing, std::string& error)
    {
        bool tePresent = false;
        std::string teValues;
        bool clPresent = false;
        unsigned long long clValue = 0;
        std::string clParseError;

        size_t start = 0;
        bool firstLine = true;
        const size_t size = headerBlock.size();
        while (start <= size)
        {
            const size_t lineEnd = headerBlock.find("\r\n", start);
            const size_t end = lineEnd == std::string::npos ? size : lineEnd;
            const std::string line = headerBlock.substr(start, end - start);
            if (firstLine)
            {
                firstLine = false;
            }
            else if (!line.empty() && line[0] != ' ' && line[0] != '\t')
            {
                const size_t colon = line.find(':');
                if (colon != std::string::npos && colon > 0)
                {
                    const std::string name = line.substr(0, colon);
                    const std::string value = TrimOws(line.substr(colon + 1));
                    if (AsciiEqualsIgnoreCase(name, "transfer-encoding"))
                    {
                        if (!tePresent) teValues = value;
                        else { teValues += ","; teValues += value; }
                        tePresent = true;
                    }
                    else if (AsciiEqualsIgnoreCase(name, "content-length"))
                    {
                        // Accept repeated identical fields / comma lists; reject conflicts and non-digits.
                        size_t p = 0;
                        if (value.empty()) clParseError = "invalid Content-Length";
                        while (p <= value.size() && clParseError.empty())
                        {
                            const size_t comma = value.find(',', p);
                            const size_t itemEnd = comma == std::string::npos ? value.size() : comma;
                            const std::string item = TrimOws(value.substr(p, itemEnd - p));
                            unsigned long long v = 0;
                            if (!ParseDecimal(item, v)) { clParseError = "invalid Content-Length"; break; }
                            if (!clPresent) { clPresent = true; clValue = v; }
                            else if (v != clValue) { clParseError = "conflicting Content-Length"; break; }
                            if (comma == std::string::npos) break;
                            p = comma + 1;
                            if (p >= value.size()) { clParseError = "invalid Content-Length"; break; }
                        }
                    }
                }
            }
            if (lineEnd == std::string::npos) break;
            start = lineEnd + 2;
        }

        if (tePresent)
        {
            // Split on commas outside quoted strings; the final transfer-coding must be chunked.
            bool finalIsChunked = false;
            size_t p = 0;
            const size_t n = teValues.size();
            while (p <= n)
            {
                size_t i = p;
                bool inQuotes = false;
                while (i < n)
                {
                    const char c = teValues[i];
                    if (c == '"' && (i == 0 || teValues[i - 1] != '\\')) inQuotes = !inQuotes;
                    if (c == ',' && !inQuotes) break;
                    ++i;
                }
                const std::string raw = teValues.substr(p, i - p);
                std::string token = TrimOws(raw);
                const size_t semi = token.find(';');
                if (semi != std::string::npos) token = TrimOws(token.substr(0, semi));
                if (!token.empty())
                {
                    finalIsChunked = AsciiEqualsIgnoreCase(token, "chunked");
                }
                if (i >= n) break;
                p = i + 1;
            }
            framing.mode = finalIsChunked ? FramingMode::Chunked : FramingMode::CloseDelimited;
            framing.contentLength = 0;
            return true;
        }

        if (!clParseError.empty())
        {
            error = clParseError;
            return false;
        }

        if (clPresent)
        {
            framing.mode = FramingMode::ContentLength;
            framing.contentLength = clValue;
        }
        else
        {
            framing.mode = FramingMode::CloseDelimited;
            framing.contentLength = 0;
        }
        return true;
    }

    class BodyDecoder
    {
    public:
        static const int kNeedInput = -2;
        static const int kError = -1;

        void Init(const Framing& framing)
        {
            mode_ = framing.mode;
            remaining_ = framing.contentLength;
            offset_ = 0;
            failed_ = false;
            if (mode_ == FramingMode::ContentLength)
            {
                state_ = remaining_ == 0 ? State::Done : State::FixedBody;
            }
            else if (mode_ == FramingMode::Chunked)
            {
                state_ = State::ChunkSizeLine;
            }
            else
            {
                state_ = State::CloseBody;
            }
        }

        // Consumes from `input` starting at the internal consumed offset. Returns >0 bytes delivered,
        // 0 only for protocol-complete end (immediate for Content-Length/terminated chunked, or EOF
        // for close-delimited), kNeedInput when more bytes are required and eof is false, kError for
        // truncated/malformed bodies. Once complete/error, stays there.
        int Read(unsigned char* out, int length, std::string& input, bool eof)
        {
            if (failed_) return kError;
            if (out == nullptr || length <= 0) return kError;
            for (;;)
            {
                switch (state_)
                {
                case State::Done:
                    return 0;

                case State::CloseBody:
                {
                    const size_t avail = Available(input);
                    if (avail > 0)
                    {
                        const size_t take = MinSize(avail, (size_t)length);
                        std::memcpy(out, input.data() + offset_, take);
                        Consume(input, take);
                        return (int)take;
                    }
                    if (eof) { state_ = State::Done; return 0; }
                    return kNeedInput;
                }

                case State::FixedBody:
                {
                    if (remaining_ == 0) { state_ = State::Done; return 0; }
                    const size_t avail = Available(input);
                    if (avail > 0)
                    {
                        size_t take = MinSize(avail, (size_t)length);
                        if ((unsigned long long)take > remaining_) take = (size_t)remaining_;
                        std::memcpy(out, input.data() + offset_, take);
                        Consume(input, take);
                        remaining_ -= take;
                        if (remaining_ == 0) state_ = State::Done;
                        return (int)take;
                    }
                    if (eof) return Fail(); // short body
                    return kNeedInput;
                }

                case State::ChunkSizeLine:
                {
                    size_t lineLen = 0;
                    const int found = FindLine(input, eof, lineLen);
                    if (found == 0) return kNeedInput;
                    if (found < 0) return Fail();
                    unsigned long long chunkSize = 0;
                    if (!ParseChunkSizeLine(input.data() + offset_, lineLen, chunkSize)) return Fail();
                    Consume(input, lineLen + 2);
                    if (chunkSize == 0)
                    {
                        state_ = State::TrailerLine;
                        continue;
                    }
                    remaining_ = chunkSize;
                    state_ = State::ChunkData;
                    continue;
                }

                case State::ChunkData:
                {
                    const size_t avail = Available(input);
                    if (avail > 0)
                    {
                        size_t take = MinSize(avail, (size_t)length);
                        if ((unsigned long long)take > remaining_) take = (size_t)remaining_;
                        std::memcpy(out, input.data() + offset_, take);
                        Consume(input, take);
                        remaining_ -= take;
                        if (remaining_ == 0) state_ = State::ChunkDataCr;
                        return (int)take;
                    }
                    if (eof) return Fail(); // truncated chunk data
                    return kNeedInput;
                }

                case State::ChunkDataCr:
                {
                    if (Available(input) == 0)
                    {
                        if (eof) return Fail();
                        return kNeedInput;
                    }
                    if (input[offset_] != '\r') return Fail();
                    Consume(input, 1);
                    state_ = State::ChunkDataLf;
                    continue;
                }

                case State::ChunkDataLf:
                {
                    if (Available(input) == 0)
                    {
                        if (eof) return Fail();
                        return kNeedInput;
                    }
                    if (input[offset_] != '\n') return Fail();
                    Consume(input, 1);
                    state_ = State::ChunkSizeLine;
                    continue;
                }

                case State::TrailerLine:
                {
                    size_t lineLen = 0;
                    const int found = FindLine(input, eof, lineLen);
                    if (found == 0) return kNeedInput;
                    if (found < 0) return Fail();
                    if (lineLen == 0)
                    {
                        Consume(input, 2);
                        state_ = State::Done;
                        return 0; // terminating chunk + trailer section complete; no TCP close needed
                    }
                    if (!IsValidTrailerLine(input.data() + offset_, lineLen)) return Fail();
                    Consume(input, lineLen + 2);
                    continue;
                }
                }
            }
        }

    private:
        enum class State { CloseBody, FixedBody, ChunkSizeLine, ChunkData, ChunkDataCr, ChunkDataLf, TrailerLine, Done };
        static const size_t kMaxLineBytes = 64 * 1024;

        size_t Available(const std::string& input) const { return input.size() - offset_; }

        void Consume(std::string& input, size_t n)
        {
            offset_ += n;
            if (offset_ >= input.size()) { input.clear(); offset_ = 0; }
            else if (offset_ > 65536 && offset_ * 2 >= input.size()) { input.erase(0, offset_); offset_ = 0; }
        }

        int Fail() { failed_ = true; return kError; }

        int FindLine(const std::string& input, bool eof, size_t& lineLen) const
        {
            const size_t avail = input.size() - offset_;
            const char* p = input.data() + offset_;
            for (size_t i = 0; i < avail; ++i)
            {
                if (i > kMaxLineBytes) return kError;
                if (p[i] == '\r')
                {
                    if (i + 1 >= avail)
                    {
                        if (eof) return kError;
                        return 0;
                    }
                    if (p[i + 1] != '\n') return kError;
                    lineLen = i;
                    return 1;
                }
                if (p[i] == '\n') return kError;
            }
            if (avail > kMaxLineBytes) return kError;
            return eof ? kError : 0;
        }

        static bool IsHex(char c, unsigned& digit)
        {
            if (c >= '0' && c <= '9') { digit = (unsigned)(c - '0'); return true; }
            if (c >= 'a' && c <= 'f') { digit = (unsigned)(c - 'a' + 10); return true; }
            if (c >= 'A' && c <= 'F') { digit = (unsigned)(c - 'A' + 10); return true; }
            return false;
        }

        static bool ParseChunkSizeLine(const char* p, size_t n, unsigned long long& out)
        {
            if (n == 0) return false;
            size_t i = 0;
            unsigned long long v = 0;
            size_t digits = 0;
            const unsigned long long maxValue = ~0ULL;
            while (i < n)
            {
                unsigned d = 0;
                if (!IsHex(p[i], d)) break;
                if (v > (maxValue - (unsigned long long)d) / 16ULL) return false;
                v = v * 16ULL + (unsigned long long)d;
                ++digits;
                ++i;
            }
            if (digits == 0) return false;
            while (i < n && (p[i] == ' ' || p[i] == '\t')) ++i;
            if (i < n && p[i] != ';') return false; // only chunk extensions allowed after the size
            out = v;
            return true;
        }

        static bool IsTokenChar(unsigned char c)
        {
            if (c <= 0x20 || c >= 0x7f) return false;
            switch (c)
            {
            case '(': case ')': case '<': case '>': case '@': case ',': case ';': case ':':
            case '\\': case '"': case '/': case '[': case ']': case '?': case '=': case '{': case '}':
                return false;
            default:
                return true;
            }
        }

        static bool IsValidTrailerLine(const char* p, size_t n)
        {
            size_t colon = 0;
            while (colon < n && p[colon] != ':') ++colon;
            if (colon == 0 || colon >= n) return false;
            for (size_t i = 0; i < colon; ++i)
            {
                if (!IsTokenChar((unsigned char)p[i])) return false;
            }
            return true;
        }

        FramingMode mode_ = FramingMode::CloseDelimited;
        State state_ = State::Done;
        unsigned long long remaining_ = 0;
        size_t offset_ = 0;
        bool failed_ = false;
    };

    // Shared production read loop: fills from the caller's supply callback whenever the decoder
    // needs more bytes. The callback returns true after appending bytes to `input`, or false when
    // it has set `eof` (connection closed). Keeps PT_DownloadRead a thin ABI wrapper and lets the
    // C++ regression exercise the same loop with an in-memory deterministic supply.
    template <typename Fill>
    inline int ReadBody(BodyDecoder& decoder, std::string& input, bool& eof, void* buffer, int length, Fill&& fill)
    {
        if (buffer == nullptr || length <= 0) return BodyDecoder::kError;
        unsigned char* out = static_cast<unsigned char*>(buffer);
        for (;;)
        {
            const int result = decoder.Read(out, length, input, eof);
            if (result != BodyDecoder::kNeedInput) return result;
            if (eof) return BodyDecoder::kError;
            const size_t before = input.size();
            const bool got = fill();
            if (!got)
            {
                if (!eof) return BodyDecoder::kError;
            }
            else if (input.size() <= before)
            {
                return BodyDecoder::kError;
            }
        }
    }
}
