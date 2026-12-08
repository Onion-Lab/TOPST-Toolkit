/*
 * TelechipsNDolphinExecutionProvider: the ONNX Runtime execution provider for the NPU of the TOPST AI-G board.
 * Our own code. The app puts the library on the board as part of the Python package telechips_ndolphin_ep.
 *
 * It is a plugin execution provider library (onnxruntime.ai/docs/execution-providers/plugin-ep-libraries): ONNX
 * Runtime loads it with RegisterExecutionProviderLibrary and calls CreateEpFactories and ReleaseEpFactory. Nothing
 * of ONNX Runtime is linked in; every call goes through the function tables ONNX Runtime hands over.
 *
 * It runs the model files TOPST Toolkit exports as "ONNX Runtime용 모델" (engine/helpers/ort_model.py) and nothing
 * else: nothing is compiled on the board. Such a file holds one EPContext operator (domain com.microsoft, source
 * TelechipsNDolphinExecutionProvider) whose ep_cache_context is an "NDEP" container:
 *
 *     32-byte header, little endian: "NDEP", version 1, length of the description, of the NPU command stream and of
 *         the weights, flags 0, two reserved numbers
 *     the description: JSON of the schema ndolphin-epctx-meta/2 (strings and whole numbers >= 0 only)
 *     npu_cmd.bin and quantized_network.bin of the toolkit, each starting at a multiple of 64 bytes
 *
 * The operator's input is a picture, uint8 [1, height, width, 3], RGB. Its outputs are the NPU's output tensors as
 * they lie in NPU memory, int8 [1, height, width, channels padded to a multiple of 32]. Everything behind them in
 * the model file are standard ONNX operators, which ONNX Runtime's CPU provider runs.
 *
 * The NPU is driven through the board's NPU library, libtcndnpu.so.1, opened at run time (its API is public:
 * github.com/topst-development/libtc-ndnpu, lib/include/npu_api.h): npu_open, network_load, buffer_alloc,
 * network_run. No vendor header and no vendor library is needed to build this file.
 *
 * Session option (key "ep.telechipsndolphinexecutionprovider.npu", or the provider option "npu"):
 *     npu    0 or 1: the NPU cluster the session uses. Default 0.
 *
 * The app's release builds it with the Arm GNU-A 9.2 cross compiler (build\board-ep.ps1):
 *     aarch64-none-linux-gnu-gcc -std=gnu11 -O2 -Wall -Wextra -Werror -fPIC -shared -fvisibility=hidden
 *         -isystem <ONNX Runtime 1.32 headers> -o libtelechips_ndolphin_ep.so telechips_ndolphin_ep.c -ldl -lpthread
 * With -DNDOLPHIN_EP_SELF_TEST the same file becomes a program that checks the parts that need neither ONNX Runtime
 * nor an NPU (the container, the description, SHA-256, the copy of a picture).
 */
#define _GNU_SOURCE
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <pthread.h>
#include <stdarg.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <unistd.h>

#include "onnxruntime_c_api.h"

#define EP_NAME "TelechipsNDolphinExecutionProvider"
#define EP_OPTION_PREFIX "ep.telechipsndolphinexecutionprovider."    /* "ep." + the name in lower case + "." */
#define EP_VENDOR "Telechips"
#define EP_VERSION "0.4.0"
#ifndef EP_BUILD
#define EP_BUILD ""                      /* "+<12 hex digits>" from the build */
#endif
#define SOURCE_FILE "telechips_ndolphin_ep.c"   /* for log lines: never the path of the build PC */

#define CONTEXT_OPERATOR "EPContext"
#define CONTEXT_DOMAIN "com.microsoft"
#define META_SCHEMA "ndolphin-epctx-meta/2"
#define PICTURE_FORMAT "rgb8"
#define MAX_META_BYTES (1u << 20)
#define MAX_JSON_DEPTH 16
#define MAX_JSON_VALUES 8192
#define MAX_OUTPUTS 64
#define MAX_SIDE 16384

#define NPU_LIBRARY "libtcndnpu.so.1"
#define NPU_CLUSTERS 2
#define NPU_RUN_ASYNC 1                  /* npu_run_mode_t, as the board's tcnnapp and the app's runner run */
#define RUN_TIMEOUT_MS 3000

/* "0.3.0+1a2b3c4d5e6f": what the factory reports. The app reads it from the marker in the file, so it knows what it
 * is about to put on a board without running it. */
static const char g_version[] = EP_VERSION EP_BUILD;
__attribute__((used)) static const char VERSION_MARKER[] = "TOPST-NDOLPHIN-EP-VERSION=" EP_VERSION EP_BUILD;

/* ------------------------------------------------------------------------------------------------------ problems */

/* Why something could not be done, in words a user can act on. */
typedef struct {
    char text[512];
} problem_t;

static bool problem(problem_t *why, const char *fmt, ...) __attribute__((format(printf, 2, 3)));
static bool problem(problem_t *why, const char *fmt, ...)
{
    va_list args;
    va_start(args, fmt);
    vsnprintf(why->text, sizeof why->text, fmt, args);
    va_end(args);
    return false;
}

static char *copy_text(const char *text)
{
    size_t n = strlen(text) + 1;
    char *copy = malloc(n);
    if (copy)
        memcpy(copy, text, n);
    return copy;
}

/* ---------------------------------------------------------------------------------------------------------- JSON */

/* The description of a network is JSON with objects, arrays, strings and whole numbers >= 0 only (the app writes it
 * that way, in ASCII). Everything else is refused. */
typedef struct json {
    char kind;                  /* 'o' object, 'a' array, 's' string, 'n' number */
    char *key;                  /* the name of a member of an object */
    char *string;
    uint64_t number;
    struct json *first, *next;  /* the values inside, the next value of the same object or array */
} json_t;

typedef struct {
    const char *at, *end;
    size_t values;
    problem_t *why;
} json_reader_t;

static void json_free(json_t *value)
{
    while (value) {
        json_t *next = value->next;
        json_free(value->first);
        free(value->key);
        free(value->string);
        free(value);
        value = next;
    }
}

static void json_space(json_reader_t *r)
{
    while (r->at < r->end && (*r->at == ' ' || *r->at == '\t' || *r->at == '\n' || *r->at == '\r'))
        r->at++;
}

static int hex_digit(char c)
{
    if (c >= '0' && c <= '9')
        return c - '0';
    if (c >= 'a' && c <= 'f')
        return c - 'a' + 10;
    if (c >= 'A' && c <= 'F')
        return c - 'A' + 10;
    return -1;
}

/* The four hex digits behind "\u"; -1 when they are not there. */
static long json_code_unit(json_reader_t *r)
{
    if (r->end - r->at < 4)
        return -1;
    long value = 0;
    for (int i = 0; i < 4; i++) {
        int digit = hex_digit(r->at[i]);
        if (digit < 0)
            return -1;
        value = value * 16 + digit;
    }
    r->at += 4;
    return value;
}

/* A string, as UTF-8; the reader stands on its opening quote. */
static char *json_string(json_reader_t *r)
{
    const char *close = r->at + 1;
    while (close < r->end && *close != '"') {
        if (*close == '\\' && close + 1 < r->end)
            close++;
        close++;
    }
    if (close >= r->end) {
        problem(r->why, "a string of the description does not end");
        return NULL;
    }
    /* an escape never turns into more bytes than it is written with */
    char *out = malloc((size_t)(close - r->at) + 1), *w = out;
    if (!out) {
        problem(r->why, "out of memory");
        return NULL;
    }
    r->at++;
    while (*r->at != '"') {
        unsigned char c = (unsigned char)*r->at++;
        if (c < 0x20 || c > 0x7E) {
            problem(r->why, "the description holds a character that is not plain ASCII");
            goto bad;
        }
        if (c != '\\') {
            *w++ = (char)c;
            continue;
        }
        char e = *r->at++;      /* there is one: the scan above stopped at an unescaped quote */
        long code;
        switch (e) {
        case '"': case '\\': case '/': *w++ = e; continue;
        case 'b': *w++ = '\b'; continue;
        case 'f': *w++ = '\f'; continue;
        case 'n': *w++ = '\n'; continue;
        case 'r': *w++ = '\r'; continue;
        case 't': *w++ = '\t'; continue;
        case 'u': break;
        default:
            problem(r->why, "the description holds an unknown escape");
            goto bad;
        }
        code = json_code_unit(r);
        if (code >= 0xD800 && code <= 0xDBFF) {         /* the first half of a character beyond U+FFFF */
            long low = -1;
            if (r->end - r->at >= 2 && r->at[0] == '\\' && r->at[1] == 'u') {
                r->at += 2;
                low = json_code_unit(r);
            }
            if (low < 0xDC00 || low > 0xDFFF)
                code = -1;
            else
                code = 0x10000 + ((code - 0xD800) << 10) + (low - 0xDC00);
        } else if (code >= 0xDC00 && code <= 0xDFFF) {
            code = -1;
        }
        if (code <= 0) {                                /* broken, half a character, or U+0000 inside a C string */
            problem(r->why, "the description holds a broken \\u escape");
            goto bad;
        }
        if (code < 0x80) {
            *w++ = (char)code;
        } else if (code < 0x800) {
            *w++ = (char)(0xC0 | (code >> 6));
            *w++ = (char)(0x80 | (code & 0x3F));
        } else if (code < 0x10000) {
            *w++ = (char)(0xE0 | (code >> 12));
            *w++ = (char)(0x80 | ((code >> 6) & 0x3F));
            *w++ = (char)(0x80 | (code & 0x3F));
        } else {
            *w++ = (char)(0xF0 | (code >> 18));
            *w++ = (char)(0x80 | ((code >> 12) & 0x3F));
            *w++ = (char)(0x80 | ((code >> 6) & 0x3F));
            *w++ = (char)(0x80 | (code & 0x3F));
        }
    }
    r->at++;
    *w = '\0';
    return out;
bad:
    free(out);
    return NULL;
}

static json_t *json_value(json_reader_t *r, int depth)
{
    json_space(r);
    if (r->at >= r->end) {
        problem(r->why, "the description ends too early");
        return NULL;
    }
    if (depth > MAX_JSON_DEPTH || ++r->values > MAX_JSON_VALUES) {
        problem(r->why, "the description is nested too deep or too long");
        return NULL;
    }
    json_t *value = calloc(1, sizeof *value);
    if (!value) {
        problem(r->why, "out of memory");
        return NULL;
    }
    char c = *r->at;
    if (c == '"') {
        value->kind = 's';
        value->string = json_string(r);
        if (!value->string)
            goto bad;
    } else if (c >= '0' && c <= '9') {
        value->kind = 'n';
        const char *start = r->at;
        while (r->at < r->end && *r->at >= '0' && *r->at <= '9') {
            unsigned digit = (unsigned)(*r->at - '0');
            if (value->number > (UINT64_MAX - digit) / 10) {
                problem(r->why, "a number of the description is too large");
                goto bad;
            }
            value->number = value->number * 10 + digit;
            r->at++;
        }
        bool leading_zero = *start == '0' && r->at - start > 1;
        bool more = r->at < r->end && (*r->at == '.' || *r->at == 'e' || *r->at == 'E');
        if (leading_zero || more) {
            problem(r->why, "the description may only hold whole numbers");
            goto bad;
        }
    } else if (c == '{' || c == '[') {
        value->kind = c == '{' ? 'o' : 'a';
        char close = c == '{' ? '}' : ']';
        json_t **link = &value->first;
        r->at++;
        json_space(r);
        if (r->at < r->end && *r->at == close) {
            r->at++;
            return value;
        }
        for (;;) {
            char *key = NULL;
            if (value->kind == 'o') {
                json_space(r);
                if (r->at >= r->end || *r->at != '"') {
                    problem(r->why, "a name is missing in the description");
                    goto bad;
                }
                key = json_string(r);
                if (!key)
                    goto bad;
                for (const json_t *m = value->first; m; m = m->next)
                    if (strcmp(m->key, key) == 0) {
                        problem(r->why, "the description gives \"%s\" twice", key);
                        free(key);
                        goto bad;
                    }
                json_space(r);
                if (r->at >= r->end || *r->at != ':') {
                    problem(r->why, "a colon is missing in the description");
                    free(key);
                    goto bad;
                }
                r->at++;
            }
            json_t *item = json_value(r, depth + 1);
            if (!item) {
                free(key);
                goto bad;
            }
            item->key = key;
            *link = item;
            link = &item->next;
            json_space(r);
            if (r->at < r->end && *r->at == ',') {
                r->at++;
                continue;
            }
            if (r->at < r->end && *r->at == close) {
                r->at++;
                break;
            }
            problem(r->why, "a comma or a closing bracket is missing in the description");
            goto bad;
        }
    } else {
        problem(r->why, "the description may only hold objects, lists, texts and whole numbers");
        goto bad;
    }
    return value;
bad:
    json_free(value);
    return NULL;
}

/* The whole text as one JSON value; NULL and why->text when it is not that. */
static json_t *json_read(const char *text, size_t length, problem_t *why)
{
    json_reader_t reader = {text, text + length, 0, why};
    json_t *value = json_value(&reader, 0);
    if (!value)
        return NULL;
    json_space(&reader);
    if (reader.at != reader.end) {
        problem(why, "something follows the description");
        json_free(value);
        return NULL;
    }
    return value;
}

static const json_t *json_member(const json_t *object, const char *key, char kind)
{
    if (!object || object->kind != 'o')
        return NULL;
    for (const json_t *m = object->first; m; m = m->next)
        if (strcmp(m->key, key) == 0)
            return m->kind == kind ? m : NULL;
    return NULL;
}

static bool json_number(const json_t *object, const char *where, const char *key, uint64_t least, uint64_t most,
                        uint64_t *out, problem_t *why)
{
    const json_t *m = json_member(object, key, 'n');
    if (!m)
        return problem(why, "the description has no number \"%s\" in %s", key, where);
    if (m->number < least || m->number > most)
        return problem(why, "\"%s\" in %s is %llu; it must lie between %llu and %llu", key, where,
                       (unsigned long long)m->number, (unsigned long long)least, (unsigned long long)most);
    *out = m->number;
    return true;
}

static const char *json_text(const json_t *object, const char *where, const char *key, problem_t *why)
{
    const json_t *m = json_member(object, key, 's');
    if (!m) {
        problem(why, "the description has no text \"%s\" in %s", key, where);
        return NULL;
    }
    return m->string;
}

/* ------------------------------------------------------------------------------------------------------- SHA-256 */

static uint32_t rotr32(uint32_t x, unsigned n) { return (x >> n) | (x << (32 - n)); }

/* SHA-256 (FIPS 180-4) of a block of memory. */
static void sha256(const uint8_t *data, size_t length, uint8_t digest[32])
{
    static const uint32_t K[64] = {
        0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
        0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
        0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
        0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
        0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
        0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
        0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
        0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2};
    uint32_t h[8] = {0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19};
    uint8_t tail[128];
    size_t blocks = length / 64, rest = length % 64;
    /* the last one or two blocks: what is left of the data, 0x80, zeros, the length in bits */
    size_t tail_blocks = rest + 9 <= 64 ? 1 : 2;
    memset(tail, 0, sizeof tail);
    if (rest)
        memcpy(tail, data + blocks * 64, rest);
    tail[rest] = 0x80;
    uint64_t bits = (uint64_t)length * 8;
    for (int i = 0; i < 8; i++)
        tail[tail_blocks * 64 - 1 - (size_t)i] = (uint8_t)(bits >> (8 * i));
    for (size_t b = 0; b < blocks + tail_blocks; b++) {
        const uint8_t *p = b < blocks ? data + b * 64 : tail + (b - blocks) * 64;
        uint32_t w[64];
        for (int i = 0; i < 16; i++)
            w[i] = (uint32_t)p[4 * i] << 24 | (uint32_t)p[4 * i + 1] << 16 | (uint32_t)p[4 * i + 2] << 8 | p[4 * i + 3];
        for (int i = 16; i < 64; i++) {
            uint32_t s0 = rotr32(w[i - 15], 7) ^ rotr32(w[i - 15], 18) ^ (w[i - 15] >> 3);
            uint32_t s1 = rotr32(w[i - 2], 17) ^ rotr32(w[i - 2], 19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16] + s0 + w[i - 7] + s1;
        }
        uint32_t a = h[0], bb = h[1], c = h[2], d = h[3], e = h[4], f = h[5], g = h[6], hh = h[7];
        for (int i = 0; i < 64; i++) {
            uint32_t s1 = rotr32(e, 6) ^ rotr32(e, 11) ^ rotr32(e, 25);
            uint32_t t1 = hh + s1 + ((e & f) ^ (~e & g)) + K[i] + w[i];
            uint32_t s0 = rotr32(a, 2) ^ rotr32(a, 13) ^ rotr32(a, 22);
            uint32_t t2 = s0 + ((a & bb) ^ (a & c) ^ (bb & c));
            hh = g; g = f; f = e; e = d + t1; d = c; c = bb; bb = a; a = t1 + t2;
        }
        h[0] += a; h[1] += bb; h[2] += c; h[3] += d; h[4] += e; h[5] += f; h[6] += g; h[7] += hh;
    }
    for (int i = 0; i < 8; i++) {
        digest[4 * i] = (uint8_t)(h[i] >> 24);
        digest[4 * i + 1] = (uint8_t)(h[i] >> 16);
        digest[4 * i + 2] = (uint8_t)(h[i] >> 8);
        digest[4 * i + 3] = (uint8_t)h[i];
    }
}

static void sha256_hex(const uint8_t *data, size_t length, char hex[65])
{
    uint8_t digest[32];
    sha256(data, length, digest);
    for (int i = 0; i < 32; i++)
        snprintf(hex + 2 * i, 3, "%02x", digest[i]);
}

/* --------------------------------------------------------------------------------------- the compiled network */

/* One output tensor of the NPU, as it lies in the NPU's output buffer. */
typedef struct {
    char *name;                 /* the name of the EPContext operator's output it belongs to */
    size_t offset, bytes;
    int64_t dims[4];            /* [1, height, width, channels padded to a multiple of 32] */
} npu_output_t;

/* What the EPContext operator carries. cmd and weights point into the container that was read. */
typedef struct {
    char *network;              /* the toolkit's name of the network, for messages */
    char *input_name;
    size_t width, height, row_bytes;        /* the picture; a row of the NPU's input buffer is row_bytes long */
    size_t input_bytes, output_bytes;       /* the NPU's input and output buffer */
    size_t output_count;
    npu_output_t *outputs;
    const uint8_t *cmd, *weights;
    size_t cmd_bytes, weights_bytes;
} context_t;

static void context_free(context_t *c)
{
    for (size_t i = 0; c->outputs && i < c->output_count; i++)
        free(c->outputs[i].name);
    free(c->outputs);
    free(c->network);
    free(c->input_name);
    memset(c, 0, sizeof *c);
}

static uint32_t le32(const uint8_t *p)
{
    return (uint32_t)p[0] | (uint32_t)p[1] << 8 | (uint32_t)p[2] << 16 | (uint32_t)p[3] << 24;
}

static uint64_t align64(uint64_t n) { return (n + 63) / 64 * 64; }

/* Whether the bytes are the file the description lists under this name (its length and its SHA-256). */
static bool context_file(const json_t *files, const char *name, const uint8_t *data, size_t bytes, problem_t *why)
{
    const json_t *file = json_member(files, name, 'o');
    uint64_t listed = 0;
    if (!file)
        return problem(why, "the description does not list %s", name);
    if (!json_number(file, name, "bytes", 0, UINT64_MAX, &listed, why))
        return false;
    const char *hash = json_text(file, name, "sha256", why);
    if (!hash)
        return false;
    char hex[65];
    sha256_hex(data, bytes, hex);
    if (listed != bytes || strcmp(hash, hex) != 0)
        return problem(why, "%s inside the model file is damaged (its length or its SHA-256 differs from what the "
                            "file says about itself); export the model again", name);
    return true;
}

/* Reads a container; what it says is checked against itself, so nothing that does not fit reaches the NPU.
 * The context keeps pointers into blob. */
static bool context_read(const uint8_t *blob, size_t size, context_t *c, problem_t *why)
{
    memset(c, 0, sizeof *c);
    why->text[0] = '\0';
    if (size < 32 || memcmp(blob, "NDEP", 4) != 0)
        return problem(why, "the NPU part of the model file is not what TOPST Toolkit writes (no NDEP container)");
    uint32_t version = le32(blob + 4), meta_bytes = le32(blob + 8), flags = le32(blob + 20);
    uint32_t cmd_bytes = le32(blob + 12), weights_bytes = le32(blob + 16);
    if (version != 1 || flags != 0)
        return problem(why, "the NPU part of the model file is of container version %u with flags %u; this "
                            "execution provider reads version 1 with flags 0 (a newer TOPST Toolkit wrote the file?)",
                       version, flags);
    uint64_t cmd_at = align64(32 + (uint64_t)meta_bytes);
    uint64_t weights_at = cmd_at + align64(cmd_bytes);
    uint64_t total = weights_at + weights_bytes;
    if ((uint64_t)size == total + 1 && blob[total] == 0)
        size = (size_t)total;       /* the 0 some ONNX Runtime versions put behind a string attribute */
    if (meta_bytes < 2 || meta_bytes > MAX_META_BYTES || cmd_bytes == 0 || weights_bytes == 0 || (uint64_t)size != total)
        return problem(why, "the NPU part of the model file is cut short or damaged (%zu bytes, its header says %llu)",
                       size, (unsigned long long)total);

    json_t *meta = json_read((const char *)blob + 32, meta_bytes, why);
    if (!meta)
        return false;
    bool ok = false;
    uint64_t n = 0, width = 0, height = 0, row = 0, in_bytes = 0, out_bytes = 0;
    const char *text = json_text(meta, "the description", "schema", why);
    if (!text)
        goto done;
    if (strcmp(text, META_SCHEMA) != 0) {
        problem(why, "the model file describes its NPU part as \"%s\"; this execution provider reads \"%s\" (the "
                     "file and the board's ONNX Runtime parts are of different TOPST Toolkit versions)", text, META_SCHEMA);
        goto done;
    }

    const json_t *network = json_member(meta, "network", 'o');
    const json_t *buffers = json_member(network, "buffers", 'o');
    const json_t *input = json_member(meta, "input", 'o');
    const json_t *outputs = json_member(meta, "outputs", 'a');
    const json_t *files = json_member(meta, "files", 'o');
    if (!network || !buffers || !input || !outputs || !files) {
        problem(why, "the description lacks one of network, network.buffers, input, outputs, files");
        goto done;
    }
    if (!(text = json_text(network, "network", "name", why)) || !(c->network = copy_text(text)))
        goto done;
    if (!(text = json_text(input, "input", "name", why)) || !(c->input_name = copy_text(text)))
        goto done;
    if (!(text = json_text(input, "input", "format", why)))
        goto done;
    if (strcmp(text, PICTURE_FORMAT) != 0) {
        problem(why, "the network takes its input as \"%s\"; this execution provider knows \"%s\" only", text, PICTURE_FORMAT);
        goto done;
    }
    if (!json_number(input, "input", "channels", 3, 3, &n, why) ||
        !json_number(input, "input", "width", 1, MAX_SIDE, &width, why) ||
        !json_number(input, "input", "height", 1, MAX_SIDE, &height, why) ||
        !json_number(input, "input", "row_bytes", width * 3, (uint64_t)MAX_SIDE * 4, &row, why) ||
        !json_number(input, "input", "bytes", row * height, row * height, &in_bytes, why) ||
        !json_number(buffers, "network.buffers", "input", in_bytes, in_bytes, &n, why) ||
        !json_number(buffers, "network.buffers", "output", 1, INT_MAX, &out_bytes, why) ||
        !json_number(buffers, "network.buffers", "code", cmd_bytes, cmd_bytes, &n, why) ||
        !json_number(buffers, "network.buffers", "weights", weights_bytes, weights_bytes, &n, why))
        goto done;
    c->width = (size_t)width;
    c->height = (size_t)height;
    c->row_bytes = (size_t)row;
    c->input_bytes = (size_t)in_bytes;      /* at most 16384 x 65536: fits the int the NPU library takes */
    c->output_bytes = (size_t)out_bytes;

    size_t count = 0;
    for (const json_t *o = outputs->first; o; o = o->next)
        count++;
    if (count < 1 || count > MAX_OUTPUTS) {
        problem(why, "the description lists %zu NPU outputs; 1 to %d are possible", count, MAX_OUTPUTS);
        goto done;
    }
    c->outputs = calloc(count, sizeof *c->outputs);
    if (!c->outputs) {
        problem(why, "out of memory");
        goto done;
    }
    c->output_count = count;
    size_t index = 0;
    for (const json_t *o = outputs->first; o; o = o->next, index++) {
        npu_output_t *out = &c->outputs[index];
        uint64_t offset = 0, bytes = 0, product = 1;
        if (o->kind != 'o') {
            problem(why, "an entry of outputs in the description is not an object");
            goto done;
        }
        if (!(text = json_text(o, "outputs", "name", why)) || !(out->name = copy_text(text)))
            goto done;
        for (size_t k = 0; k < index; k++)
            if (strcmp(c->outputs[k].name, out->name) == 0) {
                problem(why, "the description lists the NPU output \"%s\" twice", out->name);
                goto done;
            }
        if (!json_number(o, "outputs", "bytes", 1, out_bytes, &bytes, why) ||
            !json_number(o, "outputs", "offset", 0, out_bytes - bytes, &offset, why))
            goto done;
        const json_t *shape = json_member(o, "shape", 'a');
        size_t rank = 0;
        bool whole = shape != NULL;
        for (const json_t *d = shape ? shape->first : NULL; d; d = d->next, rank++) {
            if (rank >= 4 || d->kind != 'n' || d->number < 1 || d->number > (uint64_t)INT_MAX || product > bytes) {
                whole = false;
                break;
            }
            out->dims[rank] = (int64_t)d->number;
            product *= d->number;       /* both at most 2^31: no overflow */
        }
        if (!whole || rank != 4 || out->dims[0] != 1 || product != bytes) {
            problem(why, "the NPU output \"%s\" is described with a shape that is not [1, height, width, channels] "
                         "of %llu bytes", out->name, (unsigned long long)bytes);
            goto done;
        }
        out->offset = (size_t)offset;
        out->bytes = (size_t)bytes;
    }

    c->cmd = blob + cmd_at;
    c->cmd_bytes = cmd_bytes;
    c->weights = blob + weights_at;
    c->weights_bytes = weights_bytes;
    ok = context_file(files, "npu_cmd.bin", c->cmd, c->cmd_bytes, why) &&
         context_file(files, "quantized_network.bin", c->weights, c->weights_bytes, why);
done:
    json_free(meta);
    if (!ok) {
        if (!why->text[0])
            problem(why, "out of memory");
        context_free(c);
    }
    return ok;
}

/* Copies a packed RGB picture (width x height x 3 bytes) into the NPU's input buffer, whose rows are row_bytes long.
 * The bytes between the rows stay as they are (zero, from when the buffer was made). */
static void put_picture(uint8_t *npu_input, const uint8_t *rgb, size_t width, size_t height, size_t row_bytes)
{
    size_t row = width * 3;
    if (row == row_bytes) {
        memcpy(npu_input, rgb, row * height);
        return;
    }
    for (size_t y = 0; y < height; y++)
        memcpy(npu_input + y * row_bytes, rgb + y * row, row);
}

/* ------------------------------------------------------------------------------------------- the NPU library */

/* The functions of libtcndnpu.so.1 this file uses, found at run time. The handles are the library's own structs. */
static struct {
    void *library;
    void *(*npu_open)(int minor);
    int (*npu_close)(void *npu);
    void *(*network_load)(void *npu, char *cmd, size_t cmd_size, char *param, size_t param_size);
    int (*network_run)(void *net, void *in, void *out, void *status, int mode, void *perf, int timeout_in_ms);
    void *(*buffer_alloc)(void *npu, int size);
    char *(*buffer_get_addr)(void *buf);
    int (*buffer_close)(void *buf);
    void (*npu_net_free)(void *net);        /* may be missing: then free() does the same */
} npu;

/* One NPU cluster of this process. The library keeps one handle per cluster, so every session shares it. */
typedef struct {
    void *handle;
    int users;
    pthread_mutex_t running;    /* one inference at a time on a cluster */
} cluster_t;

static pthread_mutex_t g_lock = PTHREAD_MUTEX_INITIALIZER;
static cluster_t g_clusters[NPU_CLUSTERS] = {
    {NULL, 0, PTHREAD_MUTEX_INITIALIZER},
    {NULL, 0, PTHREAD_MUTEX_INITIALIZER},
};

static bool cluster_exists(int cluster)
{
    char path[32];
    snprintf(path, sizeof path, "/dev/npu%d", cluster);
    return access(path, F_OK) == 0;
}

/* Call with g_lock held. */
static bool npu_library(problem_t *why)
{
    if (npu.library)
        return true;
    void *library = dlopen(NPU_LIBRARY, RTLD_NOW | RTLD_LOCAL);
    if (!library)
        return problem(why, "the board's NPU library could not be opened (%s); is this a TOPST AI-G board?", dlerror());
#define BIND(name)                                                                          \
    do {                                                                                    \
        void *fn = dlsym(library, #name);                                                   \
        if (!fn) {                                                                          \
            dlclose(library);                                                               \
            return problem(why, "%s has no function %s", NPU_LIBRARY, #name);               \
        }                                                                                   \
        memcpy(&npu.name, &fn, sizeof fn);                                                  \
    } while (0)
    BIND(npu_open);
    BIND(npu_close);
    BIND(network_load);
    BIND(network_run);
    BIND(buffer_alloc);
    BIND(buffer_get_addr);
    BIND(buffer_close);
#undef BIND
    void *net_free = dlsym(library, "npu_net_free");
    memcpy(&npu.npu_net_free, &net_free, sizeof net_free);
    npu.library = library;
    return true;
}

static void *cluster_acquire(int cluster, problem_t *why)
{
    void *handle = NULL;
    pthread_mutex_lock(&g_lock);
    cluster_t *c = &g_clusters[cluster];
    if (npu_library(why)) {
        if (c->users == 0) {
            errno = 0;
            c->handle = npu.npu_open(cluster);
            if (!c->handle)
                problem(why, "NPU %d could not be opened (/dev/npu%d: %s)", cluster, cluster,
                        errno ? strerror(errno) : "no reason given");
        }
        if (c->handle) {
            c->users++;
            handle = c->handle;
        }
    }
    pthread_mutex_unlock(&g_lock);
    return handle;
}

static void cluster_release(int cluster)
{
    pthread_mutex_lock(&g_lock);
    cluster_t *c = &g_clusters[cluster];
    if (c->users > 0 && --c->users == 0) {
        npu.npu_close(c->handle);
        c->handle = NULL;
    }
    pthread_mutex_unlock(&g_lock);
}

/* One network loaded on an NPU cluster, with its input and output buffers. */
typedef struct network {
    struct network *next;       /* the networks of one session */
    char *name;
    int cluster;
    bool acquired;
    void *net, *in_buffer, *out_buffer;
    int net_fd;                 /* the network's file descriptor inside the library's handle; -1 when it is not known */
    uint8_t *in, *out;
    size_t width, height, row_bytes, in_bytes, out_bytes;
    size_t output_count;        /* the outputs of the node ONNX Runtime calls, in its order */
    npu_output_t *outputs;
    uint64_t status[8];         /* npu_err_bits_t of the library: a 32-bit word; room to spare */
    uint32_t perf[4];           /* npu_perf_t: elapsed_in_us, dma, comp, all */
} network_t;

static void network_close(network_t *n)
{
    if (!n)
        return;
    if (n->net) {
        /* The library's network_close only closes networks that came from files (it wants their net.so), so a
         * network loaded from memory is closed here: its handle (npu_net_t of the public header) starts with the
         * file descriptor. Without this the NPU would stay taken until the process ends. */
        if (n->net_fd > 2)
            close(n->net_fd);
        if (npu.npu_net_free)
            npu.npu_net_free(n->net);
        else
            free(n->net);
    }
    if (n->in_buffer)
        npu.buffer_close(n->in_buffer);
    if (n->out_buffer)
        npu.buffer_close(n->out_buffer);
    if (n->acquired)
        cluster_release(n->cluster);
    for (size_t i = 0; n->outputs && i < n->output_count; i++)
        free(n->outputs[i].name);
    free(n->outputs);
    free(n->name);
    free(n);
}

/* Loads the network of a context on a cluster. order[j] is the context's output that the caller's output j is. */
static network_t *network_open(const context_t *c, int cluster, const size_t *order, size_t order_count, problem_t *why)
{
    network_t *n = calloc(1, sizeof *n);
    if (!n || !(n->name = copy_text(c->network)) || !(n->outputs = calloc(order_count ? order_count : 1, sizeof *n->outputs))) {
        problem(why, "out of memory");
        goto bad;
    }
    n->cluster = cluster;
    n->net_fd = -1;
    n->width = c->width;
    n->height = c->height;
    n->row_bytes = c->row_bytes;
    n->in_bytes = c->input_bytes;
    n->out_bytes = c->output_bytes;
    for (size_t j = 0; j < order_count; j++) {
        n->outputs[j] = c->outputs[order[j]];
        n->outputs[j].name = copy_text(c->outputs[order[j]].name);
        n->output_count = j + 1;
        if (!n->outputs[j].name) {
            problem(why, "out of memory");
            goto bad;
        }
    }

    void *handle = cluster_acquire(cluster, why);
    if (!handle)
        goto bad;
    n->acquired = true;
    errno = 0;
    n->net = npu.network_load(handle, (char *)c->cmd, c->cmd_bytes, (char *)c->weights, c->weights_bytes);
    if (!n->net) {
        problem(why, "NPU %d did not take the network %s (%s). Is another program using this NPU, or is the board "
                     "short of NPU memory?", cluster, c->network, errno ? strerror(errno) : "no reason given");
        goto bad;
    }
    int fd = *(const int *)n->net;
    if (fd > 2 && fcntl(fd, F_GETFD) != -1)
        n->net_fd = fd;
    n->in_buffer = npu.buffer_alloc(handle, (int)n->in_bytes);
    n->out_buffer = npu.buffer_alloc(handle, (int)n->out_bytes);
    if (!n->in_buffer || !n->out_buffer) {
        problem(why, "the board has no NPU memory left for the buffers of %s (input %zu bytes, output %zu bytes)",
                c->network, n->in_bytes, n->out_bytes);
        goto bad;
    }
    n->in = (uint8_t *)npu.buffer_get_addr(n->in_buffer);
    n->out = (uint8_t *)npu.buffer_get_addr(n->out_buffer);
    if (!n->in || !n->out || (void *)n->in == MAP_FAILED || (void *)n->out == MAP_FAILED) {
        problem(why, "the NPU buffers of %s could not be mapped", c->network);
        goto bad;
    }
    memset(n->in, 0, n->in_bytes);
    return n;
bad:
    network_close(n);
    return NULL;
}

/* One inference: the picture in, the NPU's output buffer filled. Call with the cluster's `running` lock held. */
static bool network_infer(network_t *n, const uint8_t *rgb, problem_t *why)
{
    put_picture(n->in, rgb, n->width, n->height, n->row_bytes);
    memset(n->status, 0, sizeof n->status);
    int rc = npu.network_run(n->net, n->in_buffer, n->out_buffer, n->status, NPU_RUN_ASYNC, n->perf, RUN_TIMEOUT_MS);
    if (rc != 0)
        return problem(why, "NPU %d did not finish %s within %d ms (network_run gave %d, status 0x%08x)", n->cluster,
                       n->name, RUN_TIMEOUT_MS, rc, (unsigned)(n->status[0] & 0xFFFFFFFFu));
    return true;
}

/* ------------------------------------------------------------------------------------------------ ONNX Runtime */

static const OrtApi *g_ort;
static const OrtEpApi *g_ep;

static OrtStatus *failure(OrtErrorCode code, const char *fmt, ...) __attribute__((format(printf, 2, 3)));
static OrtStatus *failure(OrtErrorCode code, const char *fmt, ...)
{
    char text[640] = "Telechips NDolphin NPU: ";
    size_t used = strlen(text);
    va_list args;
    va_start(args, fmt);
    vsnprintf(text + used, sizeof text - used, fmt, args);
    va_end(args);
    return g_ort->CreateStatus(code, text);
}

static void say(const OrtLogger *logger, OrtLoggingLevel level, int line, const char *fmt, ...)
    __attribute__((format(printf, 4, 5)));
static void say(const OrtLogger *logger, OrtLoggingLevel level, int line, const char *fmt, ...)
{
    char text[512];
    va_list args;
    if (!logger)
        return;
    va_start(args, fmt);
    vsnprintf(text, sizeof text, fmt, args);
    va_end(args);
    OrtStatus *status = g_ort->Logger_LogMessage(logger, level, text, SOURCE_FILE, line, EP_NAME);
    if (status)
        g_ort->ReleaseStatus(status);
}

typedef struct {
    OrtEpFactory base;          /* first: ONNX Runtime's pointer to it is the pointer to this */
    OrtHardwareDevice *device;  /* the NPU, which ONNX Runtime does not find by itself */
} factory_t;

typedef struct {
    OrtEp base;
    const OrtLogger *logger;
    int cluster;
    network_t *networks;
} provider_t;

typedef struct {
    OrtNodeComputeInfo base;
    network_t *network;         /* owned by the provider */
} node_t;

/* A string attribute of an operator as bytes with a 0 behind them (malloc). *data stays NULL when the operator has
 * no such attribute. */
static OrtStatus *attribute_bytes(const OrtNode *node, const char *name, char **data, size_t *size)
{
    const OrtOpAttr *attribute = NULL;
    *data = NULL;
    *size = 0;
    OrtStatus *status = g_ort->Node_GetAttributeByName(node, name, &attribute);
    if (status) {
        if (g_ort->GetErrorCode(status) != ORT_NOT_FOUND)
            return status;
        g_ort->ReleaseStatus(status);
        return NULL;
    }
    if (!attribute)
        return NULL;
    OrtOpAttrType type = ORT_OP_ATTR_UNDEFINED;
    if ((status = g_ort->OpAttr_GetType(attribute, &type)))
        return status;
    if (type != ORT_OP_ATTR_STRING)
        return failure(ORT_INVALID_GRAPH, "the attribute %s of the EPContext operator is not a string", name);
    size_t needed = 0, stored = 0;
    status = g_ort->ReadOpAttr(attribute, ORT_OP_ATTR_STRING, NULL, 0, &needed);    /* asks for the length only */
    if (status)
        g_ort->ReleaseStatus(status);
    char *bytes = malloc(needed + 1);
    if (!bytes)
        return failure(ORT_FAIL, "out of memory for the attribute %s (%zu bytes)", name, needed);
    if (needed) {
        status = g_ort->ReadOpAttr(attribute, ORT_OP_ATTR_STRING, bytes, needed, &stored);
        if (status) {
            free(bytes);
            return status;
        }
        if (stored > needed)
            stored = needed;
    }
    bytes[stored] = '\0';
    *data = bytes;
    *size = stored;
    return NULL;
}

/* An integer attribute of an operator; *value keeps what it was when the operator has no such attribute. */
static OrtStatus *attribute_int(const OrtNode *node, const char *name, int64_t *value)
{
    const OrtOpAttr *attribute = NULL;
    OrtStatus *status = g_ort->Node_GetAttributeByName(node, name, &attribute);
    if (status) {
        if (g_ort->GetErrorCode(status) != ORT_NOT_FOUND)
            return status;
        g_ort->ReleaseStatus(status);
        return NULL;
    }
    if (!attribute)
        return NULL;
    size_t stored = 0;
    return g_ort->ReadOpAttr(attribute, ORT_OP_ATTR_INT, value, sizeof *value, &stored);
}

/* Whether an operator is an EPContext operator made for this execution provider. */
static OrtStatus *is_our_context(const OrtNode *node, bool *ours)
{
    const char *type = NULL, *domain = NULL;
    char *source = NULL;
    size_t size = 0;
    *ours = false;
    OrtStatus *status = g_ort->Node_GetOperatorType(node, &type);
    if (!status)
        status = g_ort->Node_GetDomain(node, &domain);
    if (status || !type || !domain || strcmp(type, CONTEXT_OPERATOR) != 0 || strcmp(domain, CONTEXT_DOMAIN) != 0)
        return status;
    status = attribute_bytes(node, "source", &source, &size);
    if (!status && source)
        *ours = strcmp(source, EP_NAME) == 0;
    free(source);
    return status;
}

/* The names of an operator's inputs or outputs: an array of count pointers that live as long as the graph. */
static OrtStatus *value_names(const OrtNode *node, bool outputs, const char ***names, size_t *count)
{
    *names = NULL;
    *count = 0;
    size_t n = 0;
    OrtStatus *status = outputs ? g_ort->Node_GetNumOutputs(node, &n) : g_ort->Node_GetNumInputs(node, &n);
    if (status || n == 0)
        return status;
    const OrtValueInfo **infos = calloc(n, sizeof *infos);
    const char **list = calloc(n, sizeof *list);
    if (!infos || !list)
        status = failure(ORT_FAIL, "out of memory");
    if (!status)
        status = outputs ? g_ort->Node_GetOutputs(node, infos, n) : g_ort->Node_GetInputs(node, infos, n);
    for (size_t i = 0; !status && i < n; i++) {
        if (!infos[i])
            status = failure(ORT_INVALID_GRAPH, "the EPContext operator has an input or output without a name");
        else
            status = g_ort->GetValueInfoName(infos[i], &list[i]);
        if (!status && !list[i])
            status = failure(ORT_INVALID_GRAPH, "the EPContext operator has an input or output without a name");
    }
    free(infos);
    if (status) {
        free(list);
        return status;
    }
    *names = list;
    *count = n;
    return NULL;
}

/* ---- the compute function of one EPContext operator ---- */

static OrtStatus *ORT_API_CALL node_create_state(OrtNodeComputeInfo *this_ptr, OrtNodeComputeContext *context, void **state)
{
    (void)context;
    *state = ((node_t *)this_ptr)->network;
    return NULL;
}

static void ORT_API_CALL node_release_state(OrtNodeComputeInfo *this_ptr, void *state)
{
    (void)this_ptr;
    (void)state;                /* the network belongs to the provider */
}

static OrtStatus *ORT_API_CALL node_compute(OrtNodeComputeInfo *this_ptr, void *state, OrtKernelContext *context)
{
    (void)this_ptr;
    network_t *n = state;
    const OrtValue *picture = NULL;
    const void *rgb = NULL;
    size_t bytes = 0, expected = n->width * n->height * 3;
    OrtTensorTypeAndShapeInfo *info = NULL;
    ONNXTensorElementDataType type = ONNX_TENSOR_ELEMENT_DATA_TYPE_UNDEFINED;

    OrtStatus *status = g_ort->KernelContext_GetInput(context, 0, &picture);
    if (!status && !picture)
        status = failure(ORT_INVALID_ARGUMENT, "%s was run without its picture", n->name);
    if (!status)
        status = g_ort->GetTensorTypeAndShape(picture, &info);
    if (!status)
        status = g_ort->GetTensorElementType(info, &type);
    if (info)
        g_ort->ReleaseTensorTypeAndShapeInfo(info);
    if (!status)
        status = g_ort->GetTensorSizeInBytes(picture, &bytes);
    if (!status && (type != ONNX_TENSOR_ELEMENT_DATA_TYPE_UINT8 || bytes != expected))
        status = failure(ORT_INVALID_ARGUMENT, "%s takes a picture of %zux%zu as uint8 [1, %zu, %zu, 3] (RGB, %zu "
                         "bytes); it was given %zu bytes of element type %d", n->name, n->width, n->height, n->height,
                         n->width, expected, bytes, (int)type);
    if (!status)
        status = g_ort->GetTensorData(picture, &rgb);
    if (status)
        return status;

    problem_t why = {""};
    pthread_mutex_t *running = &g_clusters[n->cluster].running;
    pthread_mutex_lock(running);
    if (!network_infer(n, rgb, &why))
        status = failure(ORT_EP_FAIL, "%s", why.text);
    for (size_t j = 0; !status && j < n->output_count; j++) {
        const npu_output_t *out = &n->outputs[j];
        OrtValue *value = NULL;
        void *data = NULL;
        size_t room = 0;
        status = g_ort->KernelContext_GetOutput(context, j, out->dims, 4, &value);
        if (status || !value)
            continue;           /* an output nobody asked for */
        status = g_ort->GetTensorSizeInBytes(value, &room);
        if (!status && room != out->bytes)
            status = failure(ORT_INVALID_GRAPH, "the model file declares the NPU output %s with %zu bytes, the NPU "
                             "gives %zu (int8 [1, %lld, %lld, %lld])", out->name, room, out->bytes,
                             (long long)out->dims[1], (long long)out->dims[2], (long long)out->dims[3]);
        if (!status)
            status = g_ort->GetTensorMutableData(value, &data);
        if (!status)
            memcpy(data, n->out + out->offset, out->bytes);
    }
    pthread_mutex_unlock(running);
    return status;
}

/* ---- the execution provider of one session ---- */

static const char *ORT_API_CALL provider_name(const OrtEp *this_ptr)
{
    (void)this_ptr;
    return EP_NAME;
}

static OrtStatus *ORT_API_CALL provider_capability(OrtEp *this_ptr, const OrtGraph *graph, OrtEpGraphSupportInfo *support)
{
    (void)this_ptr;
    size_t count = 0;
    OrtStatus *status = g_ort->Graph_GetNumNodes(graph, &count);
    if (status || count == 0)
        return status;
    const OrtNode **nodes = calloc(count, sizeof *nodes);
    if (!nodes)
        return failure(ORT_FAIL, "out of memory");
    status = g_ort->Graph_GetNodes(graph, nodes, count);
    for (size_t i = 0; !status && i < count; i++) {
        bool ours = false;
        status = is_our_context(nodes[i], &ours);
        if (!status && ours)    /* every EPContext operator is a network of its own */
            status = g_ep->EpGraphSupportInfo_AddNodesToFuse(support, &nodes[i], 1, NULL);
    }
    free(nodes);
    return status;
}

/* Loads the network of one EPContext operator. fused is the node ONNX Runtime will call in its place. */
static OrtStatus *compile_one(provider_t *p, const OrtGraph *graph, const OrtNode *fused, network_t **network)
{
    const OrtNode *node = NULL;
    const char **node_in = NULL, **node_out = NULL, **fused_in = NULL, **fused_out = NULL;
    size_t nodes = 0, node_ins = 0, node_outs = 0, fused_ins = 0, fused_outs = 0, blob_size = 0;
    size_t *order = NULL;
    char *blob = NULL;
    int64_t embed_mode = 1, main_context = 1;
    bool ours = false;
    context_t context;
    problem_t why = {""};
    memset(&context, 0, sizeof context);
    *network = NULL;

    OrtStatus *status = g_ort->Graph_GetNumNodes(graph, &nodes);
    if (!status && nodes != 1)
        status = failure(ORT_EP_FAIL, "ONNX Runtime handed over %zu operators at once; one EPContext operator was expected", nodes);
    if (!status)
        status = g_ort->Graph_GetNodes(graph, &node, 1);
    if (!status)
        status = is_our_context(node, &ours);
    if (!status && !ours)
        status = failure(ORT_EP_FAIL, "ONNX Runtime handed over an operator that is not an EPContext operator of this execution provider");
    if (!status)
        status = attribute_int(node, "embed_mode", &embed_mode);
    if (!status)
        status = attribute_int(node, "main_context", &main_context);
    if (!status && (embed_mode != 1 || main_context != 1))
        status = failure(ORT_NOT_IMPLEMENTED, "the model file keeps its NPU part outside the file or shares it between "
                         "operators (embed_mode %lld, main_context %lld); TOPST Toolkit writes 1 and 1",
                         (long long)embed_mode, (long long)main_context);
    if (!status)
        status = attribute_bytes(node, "ep_cache_context", &blob, &blob_size);
    if (!status && !blob)
        status = failure(ORT_INVALID_GRAPH, "the EPContext operator of the model file has no ep_cache_context");
    if (!status && !context_read((const uint8_t *)blob, blob_size, &context, &why))
        status = failure(ORT_INVALID_GRAPH, "%s", why.text);
    if (!status)
        status = value_names(node, false, &node_in, &node_ins);
    if (!status)
        status = value_names(node, true, &node_out, &node_outs);
    if (!status)
        status = value_names(fused, false, &fused_in, &fused_ins);
    if (!status)
        status = value_names(fused, true, &fused_out, &fused_outs);
    /* The operator's one input is the picture; its outputs are the NPU outputs of the description, in that order
     * (the names in the description are for people: a tool may have renamed the tensors of the file). */
    if (!status && (node_ins != 1 || fused_ins != 1))
        status = failure(ORT_INVALID_GRAPH, "the EPContext operator of %s must have one input, the picture (it has %zu)",
                         context.network, node_ins);
    if (!status && node_outs != context.output_count)
        status = failure(ORT_INVALID_GRAPH, "the EPContext operator of %s has %zu outputs, its NPU part describes %zu",
                         context.network, node_outs, context.output_count);
    /* ONNX Runtime numbers the outputs of the node it calls in its own order: find each one by its name */
    if (!status && !(order = calloc(fused_outs ? fused_outs : 1, sizeof *order)))
        status = failure(ORT_FAIL, "out of memory");
    for (size_t j = 0; !status && j < fused_outs; j++) {
        size_t i = 0;
        while (i < node_outs && strcmp(fused_out[j], node_out[i]) != 0)
            i++;
        if (i == node_outs)
            status = failure(ORT_EP_FAIL, "ONNX Runtime asks %s for \"%s\", which is not an output of its EPContext operator",
                             context.network, fused_out[j]);
        else
            order[j] = i;
    }
    if (!status) {
        network_t *n = network_open(&context, p->cluster, order, fused_outs, &why);
        if (!n)
            status = failure(ORT_EP_FAIL, "%s", why.text);
        else {
            say(p->logger, ORT_LOGGING_LEVEL_INFO, __LINE__, "%s is loaded on NPU %d: picture %zux%zu, %zu NPU outputs, "
                "%zu bytes of commands, %zu bytes of weights", n->name, n->cluster, n->width, n->height,
                n->output_count, context.cmd_bytes, context.weights_bytes);
            if (n->net_fd < 0)
                say(p->logger, ORT_LOGGING_LEVEL_WARNING, __LINE__, "the NPU library's network handle is not what its "
                    "public header describes; %s stays loaded on NPU %d until the process ends", n->name, n->cluster);
            *network = n;
        }
    }
    context_free(&context);
    free(blob);
    free(order);
    free(node_in);
    free(node_out);
    free(fused_in);
    free(fused_out);
    return status;
}

static OrtStatus *ORT_API_CALL provider_compile(OrtEp *this_ptr, const OrtGraph **graphs, const OrtNode **fused_nodes,
                                                size_t count, OrtNodeComputeInfo **node_compute_infos, OrtNode **ep_context_nodes)
{
    provider_t *p = (provider_t *)this_ptr;
    (void)ep_context_nodes;     /* only for sessions that write an EPContext model; these models already are one */
    for (size_t i = 0; i < count; i++)
        node_compute_infos[i] = NULL;
    for (size_t i = 0; i < count; i++) {
        network_t *network = NULL;
        OrtStatus *status = compile_one(p, graphs[i], fused_nodes[i], &network);
        node_t *node = status ? NULL : calloc(1, sizeof *node);
        if (network) {          /* the provider owns it from here on, whatever happens next */
            network->next = p->networks;
            p->networks = network;
        }
        if (!status && !node)
            status = failure(ORT_FAIL, "out of memory");
        if (status) {
            for (size_t k = 0; k < i; k++) {
                free(node_compute_infos[k]);
                node_compute_infos[k] = NULL;
            }
            return status;
        }
        node->base.ort_version_supported = ORT_API_VERSION;
        node->base.CreateState = node_create_state;
        node->base.Compute = node_compute;
        node->base.ReleaseState = node_release_state;
        node->network = network;
        node_compute_infos[i] = &node->base;
    }
    return NULL;
}

static void ORT_API_CALL provider_release_nodes(OrtEp *this_ptr, OrtNodeComputeInfo **node_compute_infos, size_t count)
{
    (void)this_ptr;
    for (size_t i = 0; i < count; i++)
        free(node_compute_infos[i]);
}

static OrtStatus *ORT_API_CALL provider_concurrent(OrtEp *this_ptr, bool *is_supported)
{
    (void)this_ptr;
    *is_supported = false;      /* one NPU cluster runs one inference at a time */
    return NULL;
}


static const char *ORT_API_CALL provider_compatibility(OrtEp *this_ptr, const OrtGraph *graph)
{
    (void)this_ptr;
    (void)graph;
    return "";                  /* nothing to note in a model: this execution provider reads models, it writes none */
}

/* ---- the factory ---- */

static const char *ORT_API_CALL factory_name(const OrtEpFactory *this_ptr)
{
    (void)this_ptr;
    return EP_NAME;
}

static const char *ORT_API_CALL factory_vendor(const OrtEpFactory *this_ptr)
{
    (void)this_ptr;
    return EP_VENDOR;
}

static uint32_t ORT_API_CALL factory_vendor_id(const OrtEpFactory *this_ptr)
{
    (void)this_ptr;
    return 0;                   /* no PCI vendor number: ONNX Runtime then goes by the vendor's name */
}

static const char *ORT_API_CALL factory_version(const OrtEpFactory *this_ptr)
{
    (void)this_ptr;
    return g_version;
}

static OrtStatus *ORT_API_CALL factory_devices(OrtEpFactory *this_ptr, const OrtHardwareDevice *const *devices, size_t num_devices,
                                               OrtEpDevice **ep_devices, size_t max_ep_devices, size_t *num_ep_devices)
{
    factory_t *factory = (factory_t *)this_ptr;
    char clusters[4 * NPU_CLUSTERS] = "";
    (void)devices;              /* ONNX Runtime does not list the NPU: it is no PCI device */
    (void)num_devices;
    *num_ep_devices = 0;
    for (int i = 0; i < NPU_CLUSTERS; i++)
        if (cluster_exists(i))
            snprintf(clusters + strlen(clusters), sizeof clusters - strlen(clusters), "%s%d", clusters[0] ? "," : "", i);
    if (!clusters[0] || max_ep_devices == 0)
        return NULL;            /* not a TOPST AI-G board: there is nothing to offer */

    OrtStatus *status = NULL;
    OrtKeyValuePairs *facts = NULL;
    if (!factory->device) {
        g_ort->CreateKeyValuePairs(&facts);
        g_ort->AddKeyValuePair(facts, "Description", "Telechips NDolphin NPU");
        status = g_ep->CreateHardwareDevice(OrtHardwareDeviceType_NPU, 0, 0, EP_VENDOR, facts, &factory->device);
        g_ort->ReleaseKeyValuePairs(facts);
        if (status)
            return status;
    }
    OrtEpDevice *device = NULL;
    g_ort->CreateKeyValuePairs(&facts);
    /* "version" is not ours to give: ONNX Runtime adds it itself, from GetVersion, and refuses one given here */
    g_ort->AddKeyValuePair(facts, "npu_clusters", clusters);
    status = g_ep->CreateEpDevice(this_ptr, factory->device, facts, NULL, &device);
    g_ort->ReleaseKeyValuePairs(facts);
    if (status)
        return status;
    ep_devices[0] = device;
    *num_ep_devices = 1;
    return NULL;
}


/* The rest of the factory. ONNX Runtime calls these whether or not an execution provider has a use for them (its
 * header does not call them optional), so each one gives the answer "nothing". */

static OrtStatus *ORT_API_CALL factory_compatibility(OrtEpFactory *this_ptr, const OrtHardwareDevice *const *devices,
                                                     size_t num_devices, const char *compatibility_info,
                                                     OrtCompiledModelCompatibility *model_compatibility)
{
    (void)this_ptr;
    (void)devices;
    (void)num_devices;
    (void)compatibility_info;
    /* TOPST Toolkit's models carry no compatibility text: what a model needs is checked when its network is read */
    *model_compatibility = OrtCompiledModelCompatibility_EP_NOT_APPLICABLE;
    return NULL;
}

static OrtStatus *ORT_API_CALL factory_best_candidate(OrtEpFactory *this_ptr, const OrtHardwareDevice *device,
                                                      const OrtKeyValuePairs *const *candidates, size_t num_candidates,
                                                      const OrtSessionOptions *session_options, size_t *selected_index)
{
    (void)this_ptr;
    (void)device;
    (void)candidates;
    (void)num_candidates;
    (void)session_options;
    *selected_index = SIZE_MAX;     /* no model packages for the NPU: none of the candidates is known to run */
    return NULL;
}

static OrtStatus *ORT_API_CALL factory_data_transfer(OrtEpFactory *this_ptr, OrtDataTransferImpl **data_transfer)
{
    (void)this_ptr;
    *data_transfer = NULL;          /* pictures and results are in ordinary memory: nothing to copy between devices */
    return NULL;
}

static bool ORT_API_CALL factory_stream_aware(const OrtEpFactory *this_ptr)
{
    (void)this_ptr;
    return false;
}

static OrtStatus *ORT_API_CALL factory_stream(OrtEpFactory *this_ptr, const OrtMemoryDevice *memory_device,
                                              const OrtKeyValuePairs *stream_options, OrtSyncStreamImpl **stream)
{
    (void)this_ptr;
    (void)memory_device;
    (void)stream_options;
    *stream = NULL;
    return NULL;
}

static OrtStatus *ORT_API_CALL factory_domain_count(OrtEpFactory *this_ptr, size_t *num_domains)
{
    (void)this_ptr;
    *num_domains = 0;               /* EPContext is an operator ONNX Runtime knows by itself */
    return NULL;
}

static OrtStatus *ORT_API_CALL factory_domains(OrtEpFactory *this_ptr, OrtCustomOpDomain **domains, size_t num_domains)
{
    (void)this_ptr;
    (void)domains;
    (void)num_domains;
    return NULL;
}

/* A session option of this execution provider; value[0] stays 0 when it was not given. */
static OrtStatus *session_option(const OrtSessionOptions *options, const char *name, char *value, size_t capacity)
{
    static const char *const prefixes[] = {EP_OPTION_PREFIX, "ep." EP_NAME "."};
    value[0] = '\0';
    for (size_t i = 0; i < sizeof prefixes / sizeof prefixes[0]; i++) {
        char key[128];
        int given = 0;
        size_t size = capacity;
        snprintf(key, sizeof key, "%s%s", prefixes[i], name);
        OrtStatus *status = g_ort->HasSessionConfigEntry(options, key, &given);
        if (status)
            return status;
        if (!given)
            continue;
        status = g_ort->GetSessionConfigEntry(options, key, value, &size);
        if (status) {
            g_ort->ReleaseStatus(status);
            return failure(ORT_INVALID_ARGUMENT, "the option %s is too long", name);
        }
        return NULL;
    }
    return NULL;
}

static OrtStatus *ORT_API_CALL factory_create(OrtEpFactory *this_ptr, const OrtHardwareDevice *const *devices,
                                              const OrtKeyValuePairs *const *ep_metadata_pairs, size_t num_devices,
                                              const OrtSessionOptions *session_options, const OrtLogger *logger, OrtEp **ep)
{
    char value[16];
    int cluster = 0;
    (void)this_ptr;
    (void)devices;
    (void)ep_metadata_pairs;
    (void)num_devices;
    *ep = NULL;
    OrtStatus *status = session_option(session_options, "npu", value, sizeof value);
    if (status)
        return status;
    if (value[0]) {
        if ((value[0] != '0' && value[0] != '1') || value[1] != '\0')
            return failure(ORT_INVALID_ARGUMENT, "the option npu must be 0 or 1, not \"%s\"", value);
        cluster = value[0] - '0';
    }
    if (!cluster_exists(cluster))
        return failure(ORT_EP_FAIL, "this board has no NPU %d (/dev/npu%d)", cluster, cluster);
    provider_t *p = calloc(1, sizeof *p);
    if (!p)
        return failure(ORT_FAIL, "out of memory");
    p->base.ort_version_supported = ORT_API_VERSION;
    p->base.GetName = provider_name;
    p->base.GetCapability = provider_capability;
    p->base.Compile = provider_compile;
    p->base.ReleaseNodeComputeInfos = provider_release_nodes;
    p->base.IsConcurrentRunSupported = provider_concurrent;
    p->base.GetCompiledModelCompatibilityInfo = provider_compatibility;
    p->logger = logger;
    p->cluster = cluster;
    *ep = &p->base;
    return NULL;
}

static void ORT_API_CALL factory_release(OrtEpFactory *this_ptr, OrtEp *ep)
{
    provider_t *p = (provider_t *)ep;
    (void)this_ptr;
    if (!p)
        return;
    while (p->networks) {
        network_t *next = p->networks->next;
        network_close(p->networks);
        p->networks = next;
    }
    free(p);
}

/* ---- what ONNX Runtime looks for in the library ---- */

#define EXPORTED __attribute__((visibility("default")))     /* the build hides everything else */

EXPORTED OrtStatus *CreateEpFactories(const char *registered_name, const OrtApiBase *ort_api_base, const OrtLogger *default_logger,
                                      OrtEpFactory **factories, size_t max_factories, size_t *num_factories)
{
    (void)registered_name;
    (void)default_logger;
    *num_factories = 0;
    const OrtApi *ort = ort_api_base->GetApi(ORT_API_VERSION);
    if (!ort) {
        /* an older ONNX Runtime: say so with whatever version of its functions it has (CreateStatus is in all) */
        const OrtApi *oldest = ort_api_base->GetApi(1);
        char text[256];
        snprintf(text, sizeof text, "Telechips NDolphin NPU: this execution provider (%s) needs ONNX Runtime 1.%d or "
                 "newer; this is ONNX Runtime %s", g_version, ORT_API_VERSION, ort_api_base->GetVersionString());
        return oldest ? oldest->CreateStatus(ORT_FAIL, text) : NULL;
    }
    g_ort = ort;
    g_ep = ort->GetEpApi();
    if (!g_ep)
        return failure(ORT_FAIL, "this ONNX Runtime has no support for plugin execution providers");
    if (max_factories < 1)
        return failure(ORT_INVALID_ARGUMENT, "ONNX Runtime left no room for the factory");
    factory_t *factory = calloc(1, sizeof *factory);
    if (!factory)
        return failure(ORT_FAIL, "out of memory");
    factory->base.ort_version_supported = ORT_API_VERSION;
    factory->base.GetName = factory_name;
    factory->base.GetVendor = factory_vendor;
    factory->base.GetVendorId = factory_vendor_id;
    factory->base.GetVersion = factory_version;
    factory->base.GetSupportedDevices = factory_devices;
    factory->base.CreateEp = factory_create;
    factory->base.ReleaseEp = factory_release;
    factory->base.ValidateCompiledModelCompatibilityInfo = factory_compatibility;
    factory->base.CreateDataTransfer = factory_data_transfer;
    factory->base.IsStreamAware = factory_stream_aware;
    factory->base.CreateSyncStreamForDevice = factory_stream;
    factory->base.GetNumCustomOpDomains = factory_domain_count;
    factory->base.GetCustomOpDomains = factory_domains;
    factory->base.SelectBestModelCandidate = factory_best_candidate;
    factories[0] = &factory->base;
    *num_factories = 1;
    return NULL;
}

EXPORTED OrtStatus *ReleaseEpFactory(OrtEpFactory *factory)
{
    factory_t *f = (factory_t *)factory;
    if (f) {
        if (f->device)
            g_ep->ReleaseHardwareDevice(f->device);
        free(f);
    }
    return NULL;
}

/* ------------------------------------------------------------------------------------------------- self-test */

#ifdef NDOLPHIN_EP_SELF_TEST

static int g_checks, g_failed;

static void check(bool ok, const char *what)
{
    g_checks++;
    if (!ok) {
        g_failed++;
        printf("FAILED: %s\n", what);
    }
}

static bool hash_is(const char *text, size_t length, const char *expected)
{
    char hex[65];
    sha256_hex((const uint8_t *)text, length, hex);
    return strcmp(hex, expected) == 0;
}

static bool json_refused(const char *text)
{
    problem_t why = {""};
    json_t *value = json_read(text, strlen(text), &why);
    json_free(value);
    return value == NULL && why.text[0] != '\0';
}

/* A container around a description; returns its length. The description may hold %C and %W: the SHA-256 of cmd and
 * of weights. */
static size_t make_container(uint8_t *blob, size_t capacity, const char *meta_format, const uint8_t *cmd, uint32_t cmd_bytes,
                             const uint8_t *weights, uint32_t weights_bytes)
{
    char meta[4096] = "", cmd_hex[65], weights_hex[65];
    sha256_hex(cmd, cmd_bytes, cmd_hex);
    sha256_hex(weights, weights_bytes, weights_hex);
    for (const char *p = meta_format; *p; p++) {
        size_t used = strlen(meta);
        if (p[0] == '%' && (p[1] == 'C' || p[1] == 'W'))
            snprintf(meta + used, sizeof meta - used, "%s", *++p == 'C' ? cmd_hex : weights_hex);
        else
            snprintf(meta + used, sizeof meta - used, "%c", *p);
    }
    uint32_t meta_bytes = (uint32_t)strlen(meta);
    size_t cmd_at = (size_t)align64(32 + meta_bytes), weights_at = cmd_at + (size_t)align64(cmd_bytes);
    size_t total = weights_at + weights_bytes;
    if (total + 1 > capacity)
        return 0;
    memset(blob, 0, capacity);
    memcpy(blob, "NDEP", 4);
    uint32_t header[7] = {1, meta_bytes, cmd_bytes, weights_bytes, 0, 0, 0};
    for (int i = 0; i < 7; i++)
        for (int b = 0; b < 4; b++)
            blob[4 + 4 * i + b] = (uint8_t)(header[i] >> (8 * b));
    memcpy(blob + 32, meta, meta_bytes);
    memcpy(blob + cmd_at, cmd, cmd_bytes);
    memcpy(blob + weights_at, weights, weights_bytes);
    return total;
}

#define GOOD_META                                                                                                     \
    "{\"files\":{\"npu_cmd.bin\":{\"bytes\":5,\"sha256\":\"%C\"},\"quantized_network.bin\":{\"bytes\":70,\"sha256\":\"%W\"}}," \
    "\"input\":{\"bytes\":48,\"channels\":3,\"format\":\"rgb8\",\"height\":3,\"name\":\"im\\uc0acges\",\"row_bytes\":16,\"width\":5}," \
    "\"network\":{\"buffers\":{\"code\":5,\"input\":48,\"output\":192,\"weights\":70,\"work\":4096},\"name\":\"tiny\"},"   \
    "\"outputs\":[{\"bytes\":64,\"name\":\"npu/a\",\"offset\":0,\"shape\":[1,1,2,32],\"tensor\":\"a\"},"                \
    "{\"bytes\":128,\"name\":\"npu/b\",\"offset\":64,\"shape\":[1,2,2,32],\"tensor\":\"b\"}],"                          \
    "\"producer\":{\"name\":\"TOPST Toolkit\",\"sdk\":\"\",\"version\":\"\"},\"schema\":\"ndolphin-epctx-meta/2\"}"

static bool container_refused(const char *meta, const uint8_t *cmd, const uint8_t *weights)
{
    static uint8_t blob[8192];
    context_t c;
    problem_t why = {""};
    size_t size = make_container(blob, sizeof blob, meta, cmd, 5, weights, 70);
    bool ok = context_read(blob, size, &c, &why);
    if (ok)
        context_free(&c);
    return !ok && why.text[0] != '\0';
}

/* The same description with one piece of text replaced by another. */
static const char *changed(const char *from, const char *to)
{
    static char text[4096];
    const char *at = strstr(GOOD_META, from);
    if (!at)
        return "";
    snprintf(text, sizeof text, "%.*s%s%s", (int)(at - GOOD_META), GOOD_META, to, at + strlen(from));
    return text;
}

static void self_test(void)
{
    /* SHA-256: the examples of FIPS 180-4 */
    check(hash_is("", 0, "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"), "sha256 of nothing");
    check(hash_is("abc", 3, "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"), "sha256 of abc");
    check(hash_is("abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq", 56,
                  "248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1"), "sha256 of 56 bytes");
    char *million = malloc(1000000);
    if (million) {
        memset(million, 'a', 1000000);
        check(hash_is(million, 1000000, "cdc76e5c9914fb9281a1c7e284d73e67f1809a48a497200e046d39ccc7112cd0"), "sha256 of a million a");
        free(million);
    }

    /* JSON */
    problem_t why = {""};
    const char *text = "{ \"a\" : 1, \"b\":[1,2,{\"c\":\"x\\u00e9\\ud83d\\ude00\\n\\\"\"}], \"d\":\"\", \"e\":18446744073709551615 }";
    json_t *value = json_read(text, strlen(text), &why);
    check(value != NULL, "json: a valid text");
    if (value) {
        const json_t *b = json_member(value, "b", 'a');
        const json_t *third = b && b->first && b->first->next ? b->first->next->next : NULL;
        const json_t *c = json_member(third, "c", 's');
        check(json_member(value, "a", 'n') && json_member(value, "a", 'n')->number == 1, "json: a number");
        check(json_member(value, "a", 's') == NULL, "json: a number is no text");
        check(c && strcmp(c->string, "x\xc3\xa9\xf0\x9f\x98\x80\n\"") == 0, "json: escapes become UTF-8");
        check(json_member(value, "d", 's') && json_member(value, "d", 's')->string[0] == '\0', "json: an empty text");
        check(json_member(value, "e", 'n') && json_member(value, "e", 'n')->number == UINT64_MAX, "json: the largest number");
        json_free(value);
    }
    static const char *const refused[] = {
        "", "{", "{\"a\":-1}", "{\"a\":1.5}", "{\"a\":1e3}", "{\"a\":01}", "{\"a\":true}", "{\"a\":null}", "{\"a\":1,}",
        "{\"a\":1}x", "{\"a\":1,\"a\":2}", "{\"a\":\"\\ud83d\"}", "{\"a\":\"\\ude00\"}", "{\"a\":\"\\u0000\"}",
        "{\"a\":\"\\x\"}", "{\"a\":\"\t\"}", "{\"a\":\"\xc3\xa9\"}", "{\"a\":\"abc}", "{\"a\":18446744073709551616}",
        "{a:1}", "[1 2]", "{\"a\" 1}", "[[[[[[[[[[[[[[[[[[1]]]]]]]]]]]]]]]]]]", "{\"a\":\"\\u12\"}", "{\"a\":\"\\"};
    for (size_t i = 0; i < sizeof refused / sizeof refused[0]; i++)
        check(json_refused(refused[i]), refused[i]);

    /* the container */
    static uint8_t blob[8192];
    uint8_t cmd[5] = {1, 2, 3, 4, 5}, weights[70];
    for (int i = 0; i < 70; i++)
        weights[i] = (uint8_t)(200 - i);
    size_t size = make_container(blob, sizeof blob, GOOD_META, cmd, 5, weights, 70);
    context_t c;
    bool ok = context_read(blob, size, &c, &why);
    check(ok, "container: a valid one");
    if (ok) {
        check(strcmp(c.network, "tiny") == 0 && strcmp(c.input_name, "im\xec\x82\xacges") == 0, "container: names");
        check(c.width == 5 && c.height == 3 && c.row_bytes == 16 && c.input_bytes == 48 && c.output_bytes == 192, "container: sizes");
        check(c.output_count == 2 && strcmp(c.outputs[1].name, "npu/b") == 0 && c.outputs[1].offset == 64 &&
              c.outputs[1].bytes == 128 && c.outputs[1].dims[0] == 1 && c.outputs[1].dims[1] == 2 &&
              c.outputs[1].dims[2] == 2 && c.outputs[1].dims[3] == 32, "container: outputs");
        check(c.cmd_bytes == 5 && memcmp(c.cmd, cmd, 5) == 0 && c.weights_bytes == 70 && memcmp(c.weights, weights, 70) == 0 &&
              (size_t)(c.cmd - blob) % 64 == 0 && (size_t)(c.weights - blob) % 64 == 0, "container: the two files");
        context_free(&c);
    }
    ok = context_read(blob, size + 1, &c, &why);        /* the byte behind it is 0 */
    check(ok, "container: one 0 behind it");
    if (ok)
        context_free(&c);
    blob[size] = 7;
    check(!context_read(blob, size + 1, &c, &why), "container: something else behind it");
    check(!context_read(blob, size - 1, &c, &why), "container: cut short");
    check(!context_read(blob, 31, &c, &why), "container: shorter than its header");
    blob[0] = 'X';
    check(!context_read(blob, size, &c, &why), "container: another magic");
    blob[0] = 'N';
    blob[4] = 2;
    check(!context_read(blob, size, &c, &why), "container: version 2");
    blob[4] = 1;
    blob[20] = 1;
    check(!context_read(blob, size, &c, &why), "container: flags");
    blob[20] = 0;
    blob[size - 1] ^= 1;
    check(!context_read(blob, size, &c, &why), "container: a changed weight");
    blob[size - 1] ^= 1;
    ok = context_read(blob, size, &c, &why);
    check(ok, "container: valid again");
    if (ok)
        context_free(&c);
    static const char *const changes[][2] = {
        {"ndolphin-epctx-meta/2", "ndolphin-epctx-meta/3"}, {"\"rgb8\"", "\"int8\""}, {"\"channels\":3", "\"channels\":4"},
        {"\"row_bytes\":16", "\"row_bytes\":14"}, {"\"bytes\":48", "\"bytes\":45"}, {"\"input\":48", "\"input\":64"},
        {"\"output\":192", "\"output\":191"}, {"\"offset\":64", "\"offset\":65"}, {"[1,2,2,32]", "[1,2,2,31]"},
        {"[1,2,2,32]", "[2,1,2,32]"}, {"[1,2,2,32]", "[1,4,32]"}, {"[1,2,2,32]", "[1,2,2,32,1]"}, {"\"npu/b\"", "\"npu/a\""},
        {"\"code\":5", "\"code\":6"}, {"\"weights\":70", "\"weights\":71"}, {"\"bytes\":5,", "\"bytes\":6,"},
        {"%C", "%W"}, {"\"width\":5", "\"width\":0"}, {"\"height\":3", "\"height\":16385"}, {"\"name\":\"tiny\"", "\"name\":7"},
        {"\"outputs\":[", "\"outputs\":[7,"}, {"\"files\":{", "\"file\":{"}, {"\"schema\"", "\"scheme\""},
        {"\"width\":5", "\"width\":5.0"}, {"\"quantized_network.bin\"", "\"weights.bin\""}};
    for (size_t i = 0; i < sizeof changes / sizeof changes[0]; i++) {
        char what[160];
        snprintf(what, sizeof what, "container: %s -> %s", changes[i][0], changes[i][1]);
        check(strstr(GOOD_META, changes[i][0]) != NULL && container_refused(changed(changes[i][0], changes[i][1]), cmd, weights), what);
    }

    /* a picture into the NPU's input buffer */
    uint8_t rgb[45], input[48];
    for (int i = 0; i < 45; i++)
        rgb[i] = (uint8_t)(i + 1);
    memset(input, 0, sizeof input);
    put_picture(input, rgb, 5, 3, 16);
    ok = true;
    for (int y = 0; y < 3; y++)
        for (int x = 0; x < 16; x++)
            ok = ok && input[y * 16 + x] == (x < 15 ? rgb[y * 15 + x] : 0);
    check(ok, "picture: rows of 15 bytes into rows of 16");
    memset(input, 0, sizeof input);
    put_picture(input, rgb, 5, 3, 15);
    check(memcmp(input, rgb, 45) == 0 && input[45] == 0, "picture: rows that need no padding");
}

static void print_text(const char *text)
{
    putchar('"');
    for (const unsigned char *p = (const unsigned char *)text; *p; p++) {
        if (*p == '"' || *p == '\\')
            printf("\\%c", *p);
        else if (*p < 0x20)
            printf("\\u%04x", *p);
        else
            putchar(*p);
    }
    putchar('"');
}

/* Prints what a container file says, as one JSON line (to compare with what the app wrote). */
static int describe(const char *path)
{
    FILE *fp = fopen(path, "rb");
    long size = 0;
    uint8_t *blob = NULL;
    if (!fp || fseek(fp, 0, SEEK_END) != 0 || (size = ftell(fp)) <= 0 || fseek(fp, 0, SEEK_SET) != 0 ||
        !(blob = malloc((size_t)size)) || fread(blob, 1, (size_t)size, fp) != (size_t)size) {
        printf("{\"problem\":\"the file could not be read\"}\n");
        if (fp)
            fclose(fp);
        free(blob);
        return 1;
    }
    fclose(fp);
    context_t c;
    problem_t why = {""};
    if (!context_read(blob, (size_t)size, &c, &why)) {
        printf("{\"problem\":");
        print_text(why.text);
        printf("}\n");
        free(blob);
        return 1;
    }
    char cmd_hex[65], weights_hex[65];
    sha256_hex(c.cmd, c.cmd_bytes, cmd_hex);
    sha256_hex(c.weights, c.weights_bytes, weights_hex);
    printf("{\"network\":");
    print_text(c.network);
    printf(",\"input\":");
    print_text(c.input_name);
    printf(",\"width\":%zu,\"height\":%zu,\"row_bytes\":%zu,\"input_bytes\":%zu,\"output_bytes\":%zu,\"cmd_bytes\":%zu,"
           "\"cmd_sha256\":\"%s\",\"weights_bytes\":%zu,\"weights_sha256\":\"%s\",\"outputs\":[",
           c.width, c.height, c.row_bytes, c.input_bytes, c.output_bytes, c.cmd_bytes, cmd_hex, c.weights_bytes, weights_hex);
    for (size_t i = 0; i < c.output_count; i++) {
        printf("%s{\"name\":", i ? "," : "");
        print_text(c.outputs[i].name);
        printf(",\"offset\":%zu,\"bytes\":%zu,\"shape\":[%lld,%lld,%lld,%lld]}", c.outputs[i].offset, c.outputs[i].bytes,
               (long long)c.outputs[i].dims[0], (long long)c.outputs[i].dims[1], (long long)c.outputs[i].dims[2],
               (long long)c.outputs[i].dims[3]);
    }
    printf("]}\n");
    context_free(&c);
    free(blob);
    return 0;
}

int main(int argc, char **argv)
{
    int bad = 0;
    if (argc < 2) {
        self_test();
        printf("%s: %d checks, %d failed\n", VERSION_MARKER, g_checks, g_failed);
        return g_failed ? 1 : 0;
    }
    for (int i = 1; i < argc; i++)
        bad |= describe(argv[i]);
    return bad;
}

#endif
