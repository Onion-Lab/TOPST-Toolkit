/*
 * TOPST Toolkit board runner: our own code. The app installs it on the TOPST AI-G board as /usr/bin/topst-runner.
 *
 * Plain C with no other dependency than the C library and the board's NPU library, libtcndnpu.so.1, whose API is
 * public (github.com/topst-development/libtc-ndnpu, lib/include/npu_api.h). So the board page works on a stock board
 * image, which has no Python. Up to version 2 this runner was a Python script; version 3 does the same in C, with the
 * same commands and the same JSON.
 *
 * It does what the board's tcnnapp does for one network (npu_open -> network_load_from_file -> network_run ->
 * network_run_postprocess), but keeps the network loaded and takes frames over stdin, so a video does not reload the
 * model for every frame, and it reports the NPU's own time (npu_perf.elapsed_in_us) that tcnnapp only draws on a
 * picture. One NPU cluster runs one model.
 *
 *     topst-runner version
 *     topst-runner monitor [--interval 2] [--once] [--count N]   board status, one JSON line per interval
 *     topst-runner serve --model DIR [--npu 0|1]                  load once; frames in on stdin, one JSON line per frame
 *     topst-runner bench --model DIR [--npu 0|1] [--count 100]
 *     topst-runner soak --model DIR [--npu 0|1] --seconds S [--every 5]   runs without a pause; speed and temperature
 *     topst-runner models [--root /usr/share/topst-toolkit]
 *     topst-runner check-libs DIR...   opens every shared library in the folders, one JSON line each
 *
 * Frames (serve): a 16-byte header, little endian: "TPF1", seq, length, kind (uint32 each), then `length` bytes.
 * kind 0 = one picture, RGB, 8 bits per channel, exactly width x height of the network (rows packed); kind 1 = stop.
 * The picture must be prepared like the toolkit's simulator does it (letterbox and resize on the PC), so the board
 * sees what the PC saw.
 *
 * Output is JSON lines. serve, bench and soak keep the original stdout for them and send the C library's stdout to
 * /dev/null, because the network's post-processing (net.so) prints every detection with printf.
 *
 * The app's release builds it with the Arm GNU-A 9.2 cross compiler (the full toolchain, for crt1.o and libdl):
 *     aarch64-none-linux-gnu-gcc -std=gnu99 -O2 -Wall -Wextra -fstack-protector-strong -D_FORTIFY_SOURCE=2 -s
 *         -DRUNNER_BUILD='"+<first 12 hex digits of this file's SHA-256>"' -o topst-runner topst_runner.c -ldl -lm
 * The build part of the version ("3+1a2b3c4d5e6f") changes with the source, so the app puts a changed runner on the
 * board even when RUNNER_VERSION stays the same.
 */
#define _GNU_SOURCE
#include <ctype.h>
#include <dirent.h>
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <glob.h>
#include <limits.h>
#include <math.h>
#include <signal.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/statvfs.h>
#include <time.h>
#include <unistd.h>

#define RUNNER_VERSION "3"
#ifndef RUNNER_BUILD
#define RUNNER_BUILD ""                  /* "+<12 hex digits>" from the build */
#endif

#define NPU_LIBRARY "libtcndnpu.so.1"
#define DEFAULT_ROOT "/usr/share/topst-toolkit"
#define STATE_DIR "/tmp/topst-runner"    /* serve, bench and soak write how busy their NPU is; monitor reads it */
#define NPU_RUN_ASYNC 1                  /* npu_run_mode_t, as tcnnapp runs by default */
#define TIMEOUT_MS 3000
#define MAX_DETECT_BOX 131072            /* the toolkit's enlight_objs_t (net.so writes into it) */
#define OBJ_SIZE 28                      /* enlight_obj_t: x_min x_max y_min y_max (float), cls (int16), 2 bytes, score (float), img_w img_h (int16) */
#define MAX_REPORTED_OBJS 1000
#define MAX_FRAME_BYTES (64u << 20)
#define MAX_MANIFEST_BYTES (1 << 20)
#define MAX_CPUS 64
#define MAX_ZONES 32

/* "3+1a2b3c4d5e6f": what `version` prints and the status line reports. The app reads it from the marker in the file,
 * so it knows what it is about to install without running it. */
static const char g_version[] = RUNNER_VERSION RUNNER_BUILD;
__attribute__((used)) static const char VERSION_MARKER[] = "TOPST-RUNNER-VERSION=" RUNNER_VERSION RUNNER_BUILD;

static const char *const LIB_DIRS[] = {"/usr/lib", "/lib", "/usr/lib64", "/lib64", "/usr/local/lib"};
static const char *const MODEL_FILES[] = {"net.so", "npu_cmd.bin", "quantized_network.bin"};

static int g_out = 1;                   /* where JSON lines go: stdout, or the original stdout after open_channel() */
static volatile sig_atomic_t g_stop;     /* a signal or a closed channel: finish the current step, clean up, end */
static volatile sig_atomic_t g_signal;

/* ------------------------------------------------------------------------------------------------- text and JSON */

typedef struct {
    char *data;
    size_t len, cap;
} text_t;

static void text_reserve(text_t *t, size_t more)
{
    if (t->len + more + 1 <= t->cap)
        return;
    size_t cap = t->cap ? t->cap : 512;
    while (cap < t->len + more + 1)
        cap *= 2;
    char *data = realloc(t->data, cap);
    if (!data) {
        fputs("topst-runner: out of memory\n", stderr);
        exit(3);
    }
    t->data = data;
    t->cap = cap;
}

static void text_addn(text_t *t, const char *s, size_t n)
{
    text_reserve(t, n);
    memcpy(t->data + t->len, s, n);
    t->len += n;
    t->data[t->len] = 0;
}

static void text_add(text_t *t, const char *s) { text_addn(t, s, strlen(s)); }

static void text_addf(text_t *t, const char *fmt, ...) __attribute__((format(printf, 2, 3)));
static void text_addf(text_t *t, const char *fmt, ...)
{
    va_list ap;
    va_start(ap, fmt);
    int n = vsnprintf(NULL, 0, fmt, ap);
    va_end(ap);
    if (n < 0)
        return;
    text_reserve(t, (size_t)n);
    va_start(ap, fmt);
    vsnprintf(t->data + t->len, (size_t)n + 1, fmt, ap);
    va_end(ap);
    t->len += (size_t)n;
}

/* Length of the valid UTF-8 sequence at s (at most n bytes long), or 0 when the bytes there are not one. */
static size_t utf8_length(const unsigned char *s, size_t n)
{
    if (s[0] < 0x80)
        return 1;
    size_t len;
    unsigned min;
    unsigned cp;
    if ((s[0] & 0xE0) == 0xC0) { len = 2; min = 0x80; cp = s[0] & 0x1F; }
    else if ((s[0] & 0xF0) == 0xE0) { len = 3; min = 0x800; cp = s[0] & 0x0F; }
    else if ((s[0] & 0xF8) == 0xF0) { len = 4; min = 0x10000; cp = s[0] & 0x07; }
    else return 0;
    if (len > n)
        return 0;
    for (size_t i = 1; i < len; i++) {
        if ((s[i] & 0xC0) != 0x80)
            return 0;
        cp = (cp << 6) | (s[i] & 0x3F);
    }
    if (cp < min || cp > 0x10FFFF || (cp >= 0xD800 && cp <= 0xDFFF))
        return 0;
    return len;
}

/* A JSON string. Bytes that are not UTF-8 become U+FFFD, so the line is always valid JSON for the app. */
static void json_str(text_t *t, const char *s)
{
    const unsigned char *p = (const unsigned char *)s;
    size_t n = strlen(s);
    text_add(t, "\"");
    for (size_t i = 0; i < n;) {
        unsigned char c = p[i];
        if (c == '"' || c == '\\') {
            char esc[3] = {'\\', (char)c, 0};
            text_add(t, esc);
            i++;
        } else if (c < 0x20) {
            text_addf(t, "\\u%04x", c);
            i++;
        } else if (c < 0x80) {
            text_addn(t, (const char *)p + i, 1);
            i++;
        } else {
            size_t len = utf8_length(p + i, n - i);
            if (len == 0) {
                text_add(t, "\\ufffd");
                i++;
            } else {
                text_addn(t, (const char *)p + i, len);
                i += len;
            }
        }
    }
    text_add(t, "\"");
}

/* A number rounded to `decimals` places, without trailing zeros (9.6, 10, 0.125). JSON has no NaN: those become 0. */
static void json_num(text_t *t, double v, int decimals)
{
    char b[64];
    if (!isfinite(v))
        v = 0;
    snprintf(b, sizeof b, "%.*f", decimals, v);
    if (strchr(b, '.')) {
        size_t n = strlen(b);
        while (n > 0 && b[n - 1] == '0')
            b[--n] = 0;
        if (n > 0 && b[n - 1] == '.')
            b[--n] = 0;
    }
    if (strcmp(b, "-0") == 0)
        strcpy(b, "0");
    text_add(t, b);
}

static void json_bool(text_t *t, int v) { text_add(t, v ? "true" : "false"); }

/* ------------------------------------------------------------------------------------------------- JSON syntax check */

/* A small JSON syntax check (RFC 8259) for a topst.json the app wrote: a broken one (an interrupted copy) is left out
 * of the listing instead of breaking it. Returns the position after the value, or NULL. */
static const char *json_value(const char *p, const char *end, int depth);

static const char *json_ws(const char *p, const char *end)
{
    while (p < end && (*p == ' ' || *p == '\t' || *p == '\n' || *p == '\r'))
        p++;
    return p;
}

static const char *json_string(const char *p, const char *end)
{
    if (p >= end || *p != '"')
        return NULL;
    p++;
    while (p < end) {
        unsigned char c = (unsigned char)*p;
        if (c == '"')
            return p + 1;
        if (c < 0x20)
            return NULL;
        if (c == '\\') {
            if (++p >= end)
                return NULL;
            if (*p == 'u') {
                for (int i = 1; i <= 4; i++)
                    if (p + i >= end || !isxdigit((unsigned char)p[i]))
                        return NULL;
                p += 5;
            } else if (strchr("\"\\/bfnrt", *p) && *p) {
                p++;
            } else {
                return NULL;
            }
        } else if (c >= 0x80) {
            size_t len = utf8_length((const unsigned char *)p, (size_t)(end - p));
            if (len == 0)
                return NULL;
            p += len;
        } else {
            p++;
        }
    }
    return NULL;
}

static const char *json_number(const char *p, const char *end)
{
    if (p < end && *p == '-')
        p++;
    if (p >= end || !isdigit((unsigned char)*p))
        return NULL;
    if (*p == '0')
        p++;
    else
        while (p < end && isdigit((unsigned char)*p))
            p++;
    if (p < end && *p == '.') {
        p++;
        if (p >= end || !isdigit((unsigned char)*p))
            return NULL;
        while (p < end && isdigit((unsigned char)*p))
            p++;
    }
    if (p < end && (*p == 'e' || *p == 'E')) {
        p++;
        if (p < end && (*p == '+' || *p == '-'))
            p++;
        if (p >= end || !isdigit((unsigned char)*p))
            return NULL;
        while (p < end && isdigit((unsigned char)*p))
            p++;
    }
    return p;
}

static const char *json_value(const char *p, const char *end, int depth)
{
    if (depth > 64)
        return NULL;
    p = json_ws(p, end);
    if (p >= end)
        return NULL;
    if (*p == '{' || *p == '[') {
        char close = *p == '{' ? '}' : ']';
        int object = *p == '{';
        p = json_ws(p + 1, end);
        if (p < end && *p == close)
            return p + 1;
        for (;;) {
            if (object) {
                p = json_string(json_ws(p, end), end);
                if (!p)
                    return NULL;
                p = json_ws(p, end);
                if (p >= end || *p != ':')
                    return NULL;
                p++;
            }
            p = json_value(p, end, depth + 1);
            if (!p)
                return NULL;
            p = json_ws(p, end);
            if (p < end && *p == ',') {
                p++;
                continue;
            }
            if (p < end && *p == close)
                return p + 1;
            return NULL;
        }
    }
    if (*p == '"')
        return json_string(p, end);
    if (*p == '-' || isdigit((unsigned char)*p))
        return json_number(p, end);
    static const char *const literals[] = {"true", "false", "null"};
    for (size_t i = 0; i < sizeof literals / sizeof *literals; i++) {
        size_t n = strlen(literals[i]);
        if ((size_t)(end - p) >= n && memcmp(p, literals[i], n) == 0)
            return p + n;
    }
    return NULL;
}

/* True when text is one JSON object and nothing else but white space. */
static int json_is_object(const char *text, size_t n)
{
    const char *end = text + n;
    const char *p = json_ws(text, end);
    if (p >= end || *p != '{')
        return 0;
    p = json_value(p, end, 0);
    return p && json_ws(p, end) == end;
}

/* The number after "key": in a small JSON text (the NPU's busy file); 0 when it is not there. */
static int json_number_field(const char *text, const char *key, double *value)
{
    char quoted[64];
    snprintf(quoted, sizeof quoted, "\"%s\"", key);
    const char *p = strstr(text, quoted);
    if (!p)
        return 0;
    p += strlen(quoted);
    while (*p == ' ' || *p == '\t')
        p++;
    if (*p != ':')
        return 0;
    p++;
    char *end;
    double v = strtod(p, &end);
    if (end == p || !isfinite(v))
        return 0;
    *value = v;
    return 1;
}

/* ------------------------------------------------------------------------------------------------- small helpers */

static double now_wall(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_REALTIME, &ts);
    return (double)ts.tv_sec + ts.tv_nsec / 1e9;
}

static double now_mono(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (double)ts.tv_sec + ts.tv_nsec / 1e9;
}

static void sleep_seconds(double s)
{
    if (s <= 0 || g_stop)
        return;
    struct timespec ts = {(time_t)s, (long)((s - (double)(time_t)s) * 1e9)};
    while (nanosleep(&ts, &ts) < 0 && errno == EINTR && !g_stop) {
    }
}

static void strip(char *s)
{
    size_t n = strlen(s);
    while (n > 0 && isspace((unsigned char)s[n - 1]))
        s[--n] = 0;
    size_t k = 0;
    while (s[k] && isspace((unsigned char)s[k]))
        k++;
    if (k)
        memmove(s, s + k, n - k + 1);
}

/* The file's text (at most size - 1 bytes) without white space at either end; -1 when it cannot be read. */
static int read_text(const char *path, char *out, size_t size)
{
    out[0] = 0;
    int fd = open(path, O_RDONLY | O_CLOEXEC);
    if (fd < 0)
        return -1;
    size_t n = 0;
    while (n < size - 1) {
        ssize_t r = read(fd, out + n, size - 1 - n);
        if (r < 0) {
            if (errno == EINTR)
                continue;
            close(fd);
            out[0] = 0;
            return -1;
        }
        if (r == 0)
            break;
        n += (size_t)r;
    }
    close(fd);
    out[n] = 0;
    strip(out);
    return 0;
}

/* "-12" or "345": an integer and nothing else. */
static int is_integer(const char *s)
{
    if (*s == '-')
        s++;
    if (!*s)
        return 0;
    for (; *s; s++)
        if (!isdigit((unsigned char)*s))
            return 0;
    return 1;
}

static int exists(const char *path) { return access(path, F_OK) == 0; }

static int is_file(const char *path)
{
    struct stat st;
    return stat(path, &st) == 0 && S_ISREG(st.st_mode);
}

static int is_dir(const char *path)
{
    struct stat st;
    return stat(path, &st) == 0 && S_ISDIR(st.st_mode);
}

static const char *base_name(const char *path, char *out, size_t size)
{
    snprintf(out, size, "%s", path);
    size_t n = strlen(out);
    while (n > 1 && out[n - 1] == '/')
        out[--n] = 0;
    const char *slash = strrchr(out, '/');
    return slash ? slash + 1 : out;
}

/* One line on the channel; on a closed channel the command stops (the app went away). The text is cleared. */
static int emit(text_t *t)
{
    text_add(t, "\n");
    const char *p = t->data;
    size_t left = t->len;
    int rc = 0;
    while (left) {
        ssize_t n = write(g_out, p, left);
        if (n < 0) {
            if (errno == EINTR)
                continue;
            g_stop = 1;
            rc = -1;
            break;
        }
        p += n;
        left -= (size_t)n;
    }
    t->len = 0;
    t->data[0] = 0;
    return rc;
}

/* Keeps the original stdout for JSON and sends whatever the C libraries print to /dev/null. */
static void open_channel(void)
{
    fflush(stdout);
    int fd = dup(1);
    if (fd < 0)
        return;
    int null = open("/dev/null", O_WRONLY);
    if (null >= 0) {
        dup2(null, 1);
        close(null);
    }
    g_out = fd;
}

/* Reads exactly n bytes; -1 at the end of the stream (also in the middle of a frame) or when the command stops. */
static int read_exact(int fd, unsigned char *buf, size_t n)
{
    size_t got = 0;
    while (got < n) {
        ssize_t r = read(fd, buf + got, n - got);
        if (r < 0) {
            if (errno == EINTR && !g_stop)
                continue;
            return -1;
        }
        if (r == 0)
            return -1;
        got += (size_t)r;
    }
    return 0;
}

static const char *post_type(int type, char *buf, size_t size)
{
    switch (type) {
    case 0: return "none";
    case 1: return "class";
    case 2: return "obj";
    case 3: return "custom";
    default:
        snprintf(buf, size, "%d", type);
        return buf;
    }
}

/* ------------------------------------------------------------------------------------------------- the NPU library */

typedef struct {
    const char *stage;
    char message[512];
} failure_t;

static int fail(failure_t *f, const char *stage, const char *fmt, ...) __attribute__((format(printf, 3, 4)));
static int fail(failure_t *f, const char *stage, const char *fmt, ...)
{
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(f->message, sizeof f->message, fmt, ap);
    va_end(ap);
    f->stage = stage;
    return -1;
}

/* The NPU library's functions (npu_api.h), found at run time: no vendor header or library is needed to build. */
static struct {
    void *(*npu_open)(int minor);
    int (*npu_close)(void *npu);
    void *(*network_load_from_file)(void *npu, char *sofile, char *cmdfile, char *paramfile);
    int (*network_get_input_width)(void *net);
    int (*network_get_input_height)(void *net);
    int (*network_get_input_size)(void *net); /* NULL when the library does not have it */
    int (*network_get_output_size)(void *net);
    int (*network_get_type)(void *net);
    void *(*buffer_alloc)(void *npu, int size);
    char *(*buffer_get_addr)(void *buf);
    int (*buffer_close)(void *buf);
    int (*network_run)(void *net, void *in, void *out, void *status, int mode, void *perf, int timeout_in_ms);
    int (*network_run_postprocess)(void *net, void *out, void *result);
    int (*network_close)(void *net);
} npu;

/* A net.so the app built with its own C code may leave libm symbols to the loader: make them available. */
static void preload_libm(void) { dlopen("libm.so.6", RTLD_NOW | RTLD_GLOBAL); }

static int load_npu_library(failure_t *f)
{
    preload_libm();
    void *lib = dlopen(NPU_LIBRARY, RTLD_NOW | RTLD_LOCAL);
    if (!lib)
        return fail(f, "library", "%s", dlerror());
#define BIND(name)                                                                       \
    do {                                                                                 \
        void *fn = dlsym(lib, #name);                                                    \
        if (!fn)                                                                         \
            return fail(f, "library", "%s has no %s", NPU_LIBRARY, #name);               \
        memcpy(&npu.name, &fn, sizeof fn);                                               \
    } while (0)
    BIND(npu_open);
    BIND(npu_close);
    BIND(network_load_from_file);
    BIND(network_get_input_width);
    BIND(network_get_input_height);
    BIND(network_get_output_size);
    BIND(network_get_type);
    BIND(buffer_alloc);
    BIND(buffer_get_addr);
    BIND(buffer_close);
    BIND(network_run);
    BIND(network_run_postprocess);
    BIND(network_close);
#undef BIND
    /* only a cross-check of the input buffer's size (net_open): the runner works without it */
    void *input_size = dlsym(lib, "network_get_input_size");
    if (input_size)
        memcpy(&npu.network_get_input_size, &input_size, sizeof input_size);
    return 0;
}

/* One network on one NPU cluster, with its input and output buffers. */
typedef struct {
    void *npu, *net, *inbuf, *outbuf;
    unsigned char *inaddr;
    int width, height, type, stride;
    unsigned char status[64]; /* npu_err_bits_t: a 32-bit word; room to spare */
    uint32_t perf[4];         /* npu_perf_t: elapsed_in_us, dma, comp, all */
    unsigned char *result;    /* enlight_objs_t, or the class result */
} network_t;

static int net_open(network_t *n, const char *model_dir, int cluster, failure_t *f)
{
    char dir[PATH_MAX], files[3][PATH_MAX + 32], missing[256] = "";
    if (model_dir[0] == '/' || !getcwd(dir, sizeof dir))
        snprintf(dir, sizeof dir, "%s", model_dir);
    else
        snprintf(dir + strlen(dir), sizeof dir - strlen(dir), "/%s", model_dir);
    for (int i = 0; i < 3; i++) {
        snprintf(files[i], sizeof files[i], "%s/%s", dir, MODEL_FILES[i]);
        if (!is_file(files[i]))
            snprintf(missing + strlen(missing), sizeof missing - strlen(missing), "%s%s", missing[0] ? ", " : "", MODEL_FILES[i]);
    }
    if (missing[0])
        return fail(f, "files", "missing in %s: %s", model_dir, missing);
    n->npu = npu.npu_open(cluster);
    if (!n->npu)
        return fail(f, "npu", "could not open NPU cluster %d", cluster);
    n->net = npu.network_load_from_file(n->npu, files[0], files[1], files[2]);
    if (!n->net)
        return fail(f, "load", "the NPU library could not load the network");
    n->width = npu.network_get_input_width(n->net);
    n->height = npu.network_get_input_height(n->net);
    n->type = npu.network_get_type(n->net);
    if (n->width <= 0 || n->height <= 0 || n->width > 16384 || n->height > 16384)
        return fail(f, "load", "the network reports an input of %dx%d", n->width, n->height);
    /* A row of the input buffer is a row of the picture rounded up to 16 bytes: the layout the compiler gives the
     * network (the input's size in network.h, IACT in network_buf.txt) and the one the simulator feeds it
     * (input.ia.bin). It is not the width rounded up to 16 pixels: the two differ for widths such as 225 or 289,
     * where the NPU would read every row a little further off (a sheared picture). */
    n->stride = (n->width * 3 + 15) / 16 * 16;
    int in_size = n->stride * n->height;
    int wanted = npu.network_get_input_size ? npu.network_get_input_size(n->net) : in_size;
    if (wanted != in_size)
        return fail(f, "input", "the network's input buffer is %d bytes, not %d rows of %d bytes: it does not take %dx%d RGB pictures",
                    wanted, n->height, n->stride, n->width, n->height);
    int out_size = npu.network_get_output_size(n->net);
    n->inbuf = npu.buffer_alloc(n->npu, in_size);
    n->outbuf = out_size > 0 ? npu.buffer_alloc(n->npu, out_size) : NULL;
    if (!n->inbuf || !n->outbuf)
        return fail(f, "buffer", "could not allocate NPU buffers (input %d, output %d bytes)", in_size, out_size);
    n->inaddr = (unsigned char *)npu.buffer_get_addr(n->inbuf);
    if (!n->inaddr)
        return fail(f, "buffer", "could not map the NPU input buffer");
    memset(n->inaddr, 0, (size_t)in_size);
    n->result = calloc(1, 4 + (size_t)MAX_DETECT_BOX * OBJ_SIZE);
    if (!n->result)
        return fail(f, "buffer", "out of memory for the results");
    return 0;
}

/* Copies one packed RGB picture of the network's size into the input buffer. */
static int net_put(network_t *n, const unsigned char *rgb, size_t len, failure_t *f)
{
    size_t row = (size_t)n->width * 3;
    if (len != row * (size_t)n->height)
        return fail(f, "frame", "a frame must be %dx%d RGB (%zu bytes), got %zu", n->width, n->height, row * (size_t)n->height, len);
    if (row == (size_t)n->stride)
        memcpy(n->inaddr, rgb, len);
    else
        for (int y = 0; y < n->height; y++)
            memcpy(n->inaddr + (size_t)y * (size_t)n->stride, rgb + (size_t)y * row, row);
    return 0;
}

/* One inference: the NPU's own time in ms. */
static int net_infer(network_t *n, double *ms, failure_t *f)
{
    int rc = npu.network_run(n->net, n->inbuf, n->outbuf, n->status, NPU_RUN_ASYNC, n->perf, TIMEOUT_MS);
    if (rc < 0)
        return fail(f, "run", "network_run returned %d", rc);
    *ms = n->perf[0] / 1000.0;
    return 0;
}

static float read_f32(const unsigned char *p) { float v; memcpy(&v, p, sizeof v); return v; }
static int16_t read_i16(const unsigned char *p) { int16_t v; memcpy(&v, p, sizeof v); return v; }
static int32_t read_i32(const unsigned char *p) { int32_t v; memcpy(&v, p, sizeof v); return v; }

/* Runs the network's post-processing (net.so); adds its result to the line (,"objs":[...] or ,"cls":N); its time in ms. */
static double net_post(network_t *n, text_t *line)
{
    double started = now_mono();
    if (n->type == 2) {
        memset(n->result, 0, 4);
        npu.network_run_postprocess(n->net, n->outbuf, n->result);
        double ms = (now_mono() - started) * 1e3;
        int count = read_i32(n->result);
        if (count < 0)
            count = 0;
        if (count > MAX_REPORTED_OBJS)
            count = MAX_REPORTED_OBJS;
        text_add(line, ",\"objs\":[");
        for (int k = 0; k < count; k++) {
            const unsigned char *o = n->result + 4 + (size_t)k * OBJ_SIZE;
            text_add(line, k ? ",[" : "[");
            json_num(line, read_f32(o + 0), 2);   /* x_min */
            text_add(line, ",");
            json_num(line, read_f32(o + 8), 2);   /* y_min */
            text_add(line, ",");
            json_num(line, read_f32(o + 4), 2);   /* x_max */
            text_add(line, ",");
            json_num(line, read_f32(o + 12), 2);  /* y_max */
            text_addf(line, ",%d,", read_i16(o + 16));
            json_num(line, read_f32(o + 20), 4);  /* score */
            text_add(line, "]");
        }
        text_add(line, "]");
        return ms;
    }
    if (n->type == 1) {
        memset(n->result, 0, 32);
        npu.network_run_postprocess(n->net, n->outbuf, n->result);
        double ms = (now_mono() - started) * 1e3;
        text_addf(line, ",\"cls\":%d", read_i32(n->result));
        return ms;
    }
    if (n->type == 3) {
        /* "unknown": the network's own code runs (it may fill nothing the app can read) */
        npu.network_run_postprocess(n->net, n->outbuf, n->result);
        return (now_mono() - started) * 1e3;
    }
    return 0.0;
}

static void net_close(network_t *n)
{
    if (n->net)
        npu.network_close(n->net);
    if (n->inbuf)
        npu.buffer_close(n->inbuf);
    if (n->outbuf)
        npu.buffer_close(n->outbuf);
    if (n->npu)
        npu.npu_close(n->npu);
    free(n->result);
    memset(n, 0, sizeof *n);
}

/* How long the NPU worked, for monitor: the total NPU time in microseconds, written about once a second. */
typedef struct {
    char path[64];
    long long busy_us, frames;
    double written;
} busy_t;

static void busy_init(busy_t *b, int cluster)
{
    memset(b, 0, sizeof *b);
    mkdir(STATE_DIR, 0755);
    snprintf(b->path, sizeof b->path, STATE_DIR "/npu%d.json", cluster);
}

static void busy_write(busy_t *b, double now)
{
    char tmp[80];
    snprintf(tmp, sizeof tmp, "%s.tmp", b->path);
    FILE *f = fopen(tmp, "w");
    if (!f)
        return;
    fprintf(f, "{\"busyUs\": %lld, \"frames\": %lld, \"t\": %.6f, \"pid\": %d}", b->busy_us, b->frames, now, (int)getpid());
    if (fclose(f) == 0)
        rename(tmp, b->path);
    b->written = now;
}

static void busy_add(busy_t *b, double ms)
{
    b->busy_us += (long long)(ms * 1000);
    b->frames++;
    double now = now_wall();
    if (now - b->written >= 1.0)
        busy_write(b, now);
}

static void busy_remove(busy_t *b) { unlink(b->path); }

/* {"error":...,"stage":...}, with "seq" first for a frame (seq >= 0). */
static void emit_failure(text_t *out, long long seq, const failure_t *f)
{
    if (seq >= 0)
        text_addf(out, "{\"seq\":%lld,\"error\":", seq);
    else
        text_add(out, "{\"error\":");
    json_str(out, f->message);
    text_add(out, ",\"stage\":");
    json_str(out, f->stage ? f->stage : "run");
    text_add(out, "}");
    emit(out);
}

/* ------------------------------------------------------------------------------------------------- serve, bench, soak */

static int cmd_serve(const char *model, int cluster)
{
    open_channel();
    text_t out = {0};
    text_reserve(&out, 4096);
    failure_t f = {0};
    network_t net = {0};
    busy_t busy;
    busy_init(&busy, cluster);
    unsigned char *payload = NULL;
    size_t capacity = 0;
    long long frames = 0;
    int rc = 2;
    char type_buf[16];

    if (load_npu_library(&f) < 0 || net_open(&net, model, cluster, &f) < 0) {
        emit_failure(&out, -1, &f);
        goto done;
    }
    text_addf(&out, "{\"ready\":true,\"version\":\"%s\",\"npu\":%d,\"w\":%d,\"h\":%d,\"type\":", g_version, cluster, net.width, net.height);
    json_str(&out, post_type(net.type, type_buf, sizeof type_buf));
    text_add(&out, "}");
    emit(&out);

    while (!g_stop) {
        unsigned char header[16];
        if (read_exact(0, header, sizeof header) < 0)
            break;
        if (memcmp(header, "TPF1", 4) != 0) {
            text_add(&out, "{\"error\":\"frame header\",\"stage\":\"frame\"}");
            emit(&out);
            goto done;
        }
        uint32_t seq, length, kind;
        memcpy(&seq, header + 4, 4);
        memcpy(&length, header + 8, 4);
        memcpy(&kind, header + 12, 4);
        if (length > MAX_FRAME_BYTES) {
            text_addf(&out, "{\"seq\":%u,\"error\":\"a frame of %u bytes is too large\",\"stage\":\"frame\"}", seq, length);
            emit(&out);
            goto done;
        }
        if (length > capacity) {
            unsigned char *grown = realloc(payload, length);
            if (!grown) {
                text_add(&out, "{\"error\":\"out of memory for a frame\",\"stage\":\"frame\"}");
                emit(&out);
                goto done;
            }
            payload = grown;
            capacity = length;
        }
        if (length && read_exact(0, payload, length) < 0)
            break;
        if (kind == 1)
            break;
        double npu_ms;
        if (net_put(&net, payload, length, &f) < 0) {
            emit_failure(&out, seq, &f);
            continue;
        }
        double started = now_mono();
        if (net_infer(&net, &npu_ms, &f) < 0) {
            emit_failure(&out, seq, &f);
            continue;
        }
        text_t result = {0};
        double post_ms = net_post(&net, &result);
        double wall_ms = (now_mono() - started) * 1e3;
        busy_add(&busy, npu_ms);
        frames++;
        text_addf(&out, "{\"seq\":%u,\"ms\":", seq);
        json_num(&out, npu_ms, 3);
        text_add(&out, ",\"post\":");
        json_num(&out, post_ms, 3);
        text_add(&out, ",\"wall\":");
        json_num(&out, wall_ms, 3);
        if (result.len)
            text_addn(&out, result.data, result.len);
        free(result.data);
        text_add(&out, "}");
        emit(&out);
    }
    text_addf(&out, "{\"done\":true,\"frames\":%lld}", frames);
    emit(&out);
    rc = 0;
done:
    busy_remove(&busy);
    net_close(&net);
    free(payload);
    free(out.data);
    return rc;
}

static int compare_doubles(const void *a, const void *b)
{
    double x = *(const double *)a, y = *(const double *)b;
    return (x > y) - (x < y);
}

static int cmd_bench(const char *model, int cluster, int count)
{
    open_channel();
    text_t out = {0};
    failure_t f = {0};
    network_t net = {0};
    busy_t busy;
    busy_init(&busy, cluster);
    int rc = 2;
    if (count < 1)
        count = 1;
    double *times = calloc((size_t)count, sizeof *times);
    int done = 0;
    if (!times) {
        fail(&f, "buffer", "out of memory");
        emit_failure(&out, -1, &f);
        goto end;
    }
    if (load_npu_library(&f) < 0 || net_open(&net, model, cluster, &f) < 0) {
        emit_failure(&out, -1, &f);
        goto end;
    }
    for (; done < count && !g_stop; done++) {
        if (net_infer(&net, &times[done], &f) < 0) {
            emit_failure(&out, -1, &f);
            goto end;
        }
        busy_add(&busy, times[done]);
    }
    if (done == 0)
        goto end;
    qsort(times, (size_t)done, sizeof *times, compare_doubles);
    double sum = 0;
    for (int i = 0; i < done; i++)
        sum += times[i];
    text_addf(&out, "{\"count\":%d,\"avg\":", done);
    json_num(&out, sum / done, 3);
    text_add(&out, ",\"min\":");
    json_num(&out, times[0], 3);
    text_add(&out, ",\"max\":");
    json_num(&out, times[done - 1], 3);
    text_add(&out, ",\"median\":");
    json_num(&out, times[done / 2], 3);
    text_addf(&out, ",\"npu\":%d,\"w\":%d,\"h\":%d}", cluster, net.width, net.height);
    emit(&out);
    rc = 0;
end:
    busy_remove(&busy);
    net_close(&net);
    free(times);
    free(out.data);
    return rc;
}

static double max_temperature(void);

/* Runs the network without a pause for `seconds`; a line every `every` seconds: runs, average time, temperature. */
static int cmd_soak(const char *model, int cluster, double seconds, double every)
{
    open_channel();
    text_t out = {0};
    failure_t f = {0};
    network_t net = {0};
    busy_t busy;
    busy_init(&busy, cluster);
    int rc = 2;
    if (every < 0.1)
        every = 0.1;
    if (load_npu_library(&f) < 0 || net_open(&net, model, cluster, &f) < 0) {
        emit_failure(&out, -1, &f);
        goto end;
    }
    double start = now_wall(), end_at = start + seconds, report = start + every;
    long long runs = 0, window = 0;
    double window_ms = 0;
    text_add(&out, "{\"t\":0,\"runs\":0,\"avg\":0,\"temp\":");
    json_num(&out, max_temperature(), 1);
    text_addf(&out, ",\"npu\":%d}", cluster);
    emit(&out);
    while (!g_stop) {
        double ms;
        if (net_infer(&net, &ms, &f) < 0) {
            emit_failure(&out, -1, &f);
            goto end;
        }
        busy_add(&busy, ms);
        runs++;
        window++;
        window_ms += ms;
        double now = now_wall();
        if (now >= report || now >= end_at) {
            text_add(&out, "{\"t\":");
            json_num(&out, now - start, 1);
            text_addf(&out, ",\"runs\":%lld,\"avg\":", runs);
            json_num(&out, window_ms / (double)window, 3);
            text_add(&out, ",\"temp\":");
            json_num(&out, max_temperature(), 1);
            text_add(&out, "}");
            emit(&out);
            window = 0;
            window_ms = 0;
            report = now + every;
        }
        if (now >= end_at)
            break;
    }
    text_addf(&out, "{\"done\":true,\"runs\":%lld,\"seconds\":", runs);
    json_num(&out, now_wall() - start, 1);
    text_add(&out, "}");
    emit(&out);
    rc = 0;
end:
    busy_remove(&busy);
    net_close(&net);
    free(out.data);
    return rc;
}

/* ------------------------------------------------------------------------------------------------- board status */

typedef struct {
    unsigned long long total, idle;
    int present;
} cpu_time_t;

static void cpu_times(cpu_time_t cores[MAX_CPUS])
{
    static char text[32768];
    memset(cores, 0, sizeof(cpu_time_t) * MAX_CPUS);
    if (read_text("/proc/stat", text, sizeof text) < 0)
        return;
    char *save = NULL;
    for (char *line = strtok_r(text, "\n", &save); line; line = strtok_r(NULL, "\n", &save)) {
        if (strncmp(line, "cpu", 3) != 0 || !isdigit((unsigned char)line[3]))
            continue;
        char *p = line + 3;
        long k = strtol(p, &p, 10);
        if (k < 0 || k >= MAX_CPUS)
            continue;
        unsigned long long v[8] = {0};
        int got = 0;
        for (; got < 8; got++) {
            char *e;
            v[got] = strtoull(p, &e, 10);
            if (e == p)
                break;
            p = e;
        }
        if (got < 5)
            continue;
        unsigned long long total = 0;
        for (int i = 0; i < got; i++)
            total += v[i];
        cores[k].total = total;
        cores[k].idle = v[3] + v[4]; /* idle + iowait */
        cores[k].present = 1;
    }
}

typedef struct {
    long long total, avail, cma_total, cma_free;
} meminfo_t;

static meminfo_t meminfo(void)
{
    static char text[16384];
    meminfo_t m = {0, 0, 0, 0};
    if (read_text("/proc/meminfo", text, sizeof text) < 0)
        return m;
    char *save = NULL;
    for (char *line = strtok_r(text, "\n", &save); line; line = strtok_r(NULL, "\n", &save)) {
        char *colon = strchr(line, ':');
        if (!colon)
            continue;
        *colon = 0;
        long long kb = strtoll(colon + 1, NULL, 10);
        if (strcmp(line, "MemTotal") == 0) m.total = kb * 1024;
        else if (strcmp(line, "MemAvailable") == 0) m.avail = kb * 1024;
        else if (strcmp(line, "CmaTotal") == 0) m.cma_total = kb * 1024;
        else if (strcmp(line, "CmaFree") == 0) m.cma_free = kb * 1024;
    }
    return m;
}

typedef struct {
    char name[64];
    double c;
} temp_t;

static int temperatures(temp_t *out, int max)
{
    glob_t g;
    int n = 0;
    if (glob("/sys/class/thermal/thermal_zone*", 0, NULL, &g) != 0)
        return 0;
    for (size_t i = 0; i < g.gl_pathc && n < max; i++) {
        char path[PATH_MAX], text[64], base[PATH_MAX];
        snprintf(path, sizeof path, "%s/temp", g.gl_pathv[i]);
        if (read_text(path, text, sizeof text) < 0 || !is_integer(text))
            continue;
        snprintf(path, sizeof path, "%s/type", g.gl_pathv[i]);
        if (read_text(path, out[n].name, sizeof out[n].name) < 0)
            snprintf(out[n].name, sizeof out[n].name, "%s", base_name(g.gl_pathv[i], base, sizeof base));
        out[n].c = round(strtoll(text, NULL, 10) / 1000.0 * 10) / 10;
        n++;
    }
    globfree(&g);
    return n;
}

static double max_temperature(void)
{
    temp_t temps[MAX_ZONES];
    int n = temperatures(temps, MAX_ZONES);
    double best = 0;
    for (int i = 0; i < n; i++)
        if (i == 0 || temps[i].c > best)
            best = temps[i].c;
    return best;
}

static void default_interface(char *out, size_t size)
{
    static char text[8192];
    out[0] = 0;
    if (read_text("/proc/net/route", text, sizeof text) < 0)
        return;
    char *save = NULL;
    int first = 1;
    for (char *line = strtok_r(text, "\n", &save); line; line = strtok_r(NULL, "\n", &save)) {
        if (first) {
            first = 0;
            continue;
        }
        char iface[64], dest[64];
        if (sscanf(line, "%63s %63s", iface, dest) == 2 && strcmp(dest, "00000000") == 0) {
            snprintf(out, size, "%s", iface);
            return;
        }
    }
}

typedef struct {
    long long busy_us;
    double t;
    int valid;
} npu_prev_t;

/* Percent of the last interval the NPU cluster spent on this runner's inferences (0 when nothing runs). */
static int npu_busy(int cluster, npu_prev_t *prev)
{
    char path[64], text[512];
    double busy_us, t;
    snprintf(path, sizeof path, STATE_DIR "/npu%d.json", cluster);
    if (read_text(path, text, sizeof text) < 0 || !json_number_field(text, "busyUs", &busy_us) || !json_number_field(text, "t", &t)) {
        prev->valid = 0;
        return 0;
    }
    if (now_wall() - t > 3) {
        prev->valid = 0;
        return 0;
    }
    npu_prev_t last = *prev;
    prev->busy_us = (long long)busy_us;
    prev->t = t;
    prev->valid = 1;
    if (!last.valid || t <= last.t)
        return 0;
    double percent = ((long long)busy_us - last.busy_us) / ((t - last.t) * 1e6) * 100;
    long r = (long)nearbyint(percent);
    return r < 0 ? 0 : r > 100 ? 100 : (int)r;
}

static void space(text_t *t, const char *key, const char *path)
{
    struct statvfs s;
    unsigned long long total = 0, free_bytes = 0;
    if (statvfs(path, &s) == 0) {
        total = (unsigned long long)s.f_blocks * s.f_frsize;
        free_bytes = (unsigned long long)s.f_bavail * s.f_frsize;
    }
    text_addf(t, ",\"%s\":{\"total\":%llu,\"free\":%llu}", key, total, free_bytes);
}

static void status_line(text_t *t, cpu_time_t prev_cpu[MAX_CPUS], npu_prev_t prev_npu[2])
{
    cpu_time_t cpu[MAX_CPUS];
    cpu_times(cpu);
    double cores[MAX_CPUS];
    int count = 0;
    for (int k = 0; k < MAX_CPUS; k++) {
        if (!cpu[k].present)
            continue;
        double v = 0.0;
        if (prev_cpu[k].present && cpu[k].total > prev_cpu[k].total) {
            double dt = (double)(cpu[k].total - prev_cpu[k].total);
            double di = (double)cpu[k].idle - (double)prev_cpu[k].idle;
            v = 100.0 * (dt - di) / dt;
            if (v < 0)
                v = 0;
        }
        cores[count++] = round(v * 10) / 10;
    }
    memcpy(prev_cpu, cpu, sizeof cpu);

    char host[256] = "", os_name[256] = "", iface[64], speed[32] = "", text[4096];
    gethostname(host, sizeof host - 1);
    if (read_text("/etc/os-release", text, sizeof text) == 0) {
        char *save = NULL;
        for (char *line = strtok_r(text, "\n", &save); line; line = strtok_r(NULL, "\n", &save))
            if (strncmp(line, "PRETTY_NAME=", 12) == 0) {
                snprintf(os_name, sizeof os_name, "%s", line + 12);
                strip(os_name);
                size_t n = strlen(os_name);
                while (n > 0 && os_name[n - 1] == '"')
                    os_name[--n] = 0;
                size_t k = 0;
                while (os_name[k] == '"')
                    k++;
                memmove(os_name, os_name + k, n - k + 1);
            }
    }
    long long uptime = 0;
    if (read_text("/proc/uptime", text, sizeof text) == 0)
        uptime = (long long)strtod(text, NULL);
    default_interface(iface, sizeof iface);
    if (iface[0]) {
        char path[128];
        snprintf(path, sizeof path, "/sys/class/net/%s/speed", iface);
        read_text(path, speed, sizeof speed);
    }
    meminfo_t mem = meminfo();
    temp_t temps[MAX_ZONES];
    int ntemps = temperatures(temps, MAX_ZONES);

    text_add(t, "{\"t\":");
    json_num(t, now_wall(), 1);
    text_add(t, ",\"host\":");
    json_str(t, host);
    text_add(t, ",\"os\":");
    json_str(t, os_name);
    text_addf(t, ",\"uptime\":%lld,\"cpu\":[", uptime);
    double sum = 0;
    for (int i = 0; i < count; i++) {
        if (i)
            text_add(t, ",");
        json_num(t, cores[i], 1);
        sum += cores[i];
    }
    text_add(t, "],\"cpuAll\":");
    json_num(t, count ? sum / count : 0, 1);
    text_addf(t, ",\"mem\":{\"total\":%lld,\"avail\":%lld},\"npuMem\":{\"total\":%lld,\"free\":%lld},\"temps\":[",
              mem.total, mem.avail, mem.cma_total, mem.cma_free);
    for (int i = 0; i < ntemps; i++) {
        text_add(t, i ? ",{\"name\":" : "{\"name\":");
        json_str(t, temps[i].name);
        text_add(t, ",\"c\":");
        json_num(t, temps[i].c, 1);
        text_add(t, "}");
    }
    text_add(t, "]");
    space(t, "disk", "/");
    space(t, "tmp", "/tmp");
    text_add(t, ",\"net\":{\"name\":");
    json_str(t, iface);
    text_addf(t, ",\"mbps\":%lld},\"npu\":[", is_integer(speed) ? strtoll(speed, NULL, 10) : 0LL);
    for (int cluster = 0; cluster < 2; cluster++) {
        char path[96], enabled[32];
        snprintf(path, sizeof path, "/sys/kernel/debug/clk/npubus%d_core/clk_enable_count", cluster);
        int on = read_text(path, enabled, sizeof enabled) == 0 && enabled[0] && enabled[0] != '-' && is_integer(enabled)
                 && strtoll(enabled, NULL, 10) > 0;
        text_add(t, cluster ? ",{\"on\":" : "{\"on\":");
        json_bool(t, on);
        text_addf(t, ",\"busy\":%d}", npu_busy(cluster, &prev_npu[cluster]));
    }
    /* what a model needs on the board: the NPU library and the two NPU devices */
    int lib = 0;
    for (size_t i = 0; i < sizeof LIB_DIRS / sizeof *LIB_DIRS && !lib; i++) {
        char path[128];
        snprintf(path, sizeof path, "%s/%s", LIB_DIRS[i], NPU_LIBRARY);
        lib = exists(path);
    }
    text_add(t, "],\"lib\":");
    json_bool(t, lib);
    text_add(t, ",\"dev\":[");
    json_bool(t, exists("/dev/npu0"));
    text_add(t, ",");
    json_bool(t, exists("/dev/npu1"));
    text_add(t, "],\"runner\":");
    json_str(t, g_version);
    text_add(t, "}");
}

static int cmd_monitor(double interval, int once, long count)
{
    cpu_time_t prev_cpu[MAX_CPUS];
    npu_prev_t prev_npu[2] = {{0, 0, 0}, {0, 0, 0}};
    text_t out = {0};
    if (interval < 0.05)
        interval = 0.05;
    cpu_times(prev_cpu);
    sleep_seconds(interval < 0.5 ? interval : 0.5);
    for (long n = 1; !g_stop; n++) {
        status_line(&out, prev_cpu, prev_npu);
        if (emit(&out) < 0)
            break;
        if (once || (count > 0 && n >= count))
            break;
        sleep_seconds(interval);
    }
    free(out.data);
    return g_signal ? 130 : 0;
}

/* ------------------------------------------------------------------------------------------------- models */

typedef struct {               /* the start of enlight_network_t (network.h of the toolkit) */
    const char *network_name;
    int post_proc;
    int batch_size;
    int img_sizes[3];
} network_instance_t;

/* What a model folder holds, read from its net.so without touching the NPU. */
static void describe(text_t *t, const char *folder, int by_app)
{
    char path[PATH_MAX + 32], base[PATH_MAX], type_buf[16];
    text_add(t, "{\"path\":");
    json_str(t, folder);
    text_add(t, ",\"name\":");
    json_str(t, base_name(folder, base, sizeof base));

    snprintf(path, sizeof path, "%s/net.so", folder);
    void *so = dlopen(path, RTLD_NOW | RTLD_LOCAL);
    if (!so) {
        const char *error = dlerror();
        text_add(t, ",\"error\":");
        json_str(t, error ? error : "could not load net.so");
    } else {
        const network_instance_t *inst = dlsym(so, "network_instance");
        if (!inst) {
            text_add(t, ",\"error\":\"net.so has no network_instance\"");
        } else {
            text_add(t, ",\"type\":");
            json_str(t, post_type(inst->post_proc, type_buf, sizeof type_buf));
            if (inst->img_sizes[1] && inst->img_sizes[2])
                text_addf(t, ",\"input\":[%d,%d]", inst->img_sizes[1], inst->img_sizes[2]);
            else
                text_add(t, ",\"input\":[]");
        }
        dlclose(so);
    }

    long long bytes = 0;
    for (int i = 0; i < 3; i++) {
        struct stat st;
        snprintf(path, sizeof path, "%s/%s", folder, MODEL_FILES[i]);
        if (stat(path, &st) == 0 && S_ISREG(st.st_mode))
            bytes += (long long)st.st_size;
    }
    text_addf(t, ",\"bytes\":%lld", bytes);

    snprintf(path, sizeof path, "%s/topst.json", folder);
    struct stat st;
    if (stat(path, &st) == 0 && S_ISREG(st.st_mode) && st.st_size > 0 && st.st_size <= MAX_MANIFEST_BYTES) {
        char *manifest = malloc((size_t)st.st_size + 1);
        if (manifest && read_text(path, manifest, (size_t)st.st_size + 1) == 0 && json_is_object(manifest, strlen(manifest))) {
            for (char *p = manifest; *p; p++)
                if (*p == '\n' || *p == '\r' || *p == '\t')
                    *p = ' ';      /* outside strings only: inside one they would not be valid JSON */
            text_add(t, ",\"manifest\":");
            text_add(t, manifest);
        }
        free(manifest);
    }
    snprintf(path, sizeof path, "%s/net.so", folder);
    if (stat(path, &st) == 0)
        text_addf(t, ",\"mtime\":%lld", (long long)st.st_mtime);
    text_add(t, ",\"app\":");
    json_bool(t, by_app);
    text_add(t, "}");
}

static int cmd_models(const char *root)
{
    text_t out = {0};
    char pattern[PATH_MAX], so[PATH_MAX + 16];
    int count = 0;
    preload_libm();
    text_add(&out, "{\"models\":[");
    snprintf(pattern, sizeof pattern, "%s/*", root);
    glob_t g;
    if (glob(pattern, 0, NULL, &g) == 0) {
        for (size_t i = 0; i < g.gl_pathc; i++) {
            snprintf(so, sizeof so, "%s/net.so", g.gl_pathv[i]);
            if (is_dir(g.gl_pathv[i]) && is_file(so)) {
                if (count++)
                    text_add(&out, ",");
                describe(&out, g.gl_pathv[i], 1);
            }
        }
        globfree(&g);
    }
    if (glob("/usr/share/*_quantized", 0, NULL, &g) == 0) {
        for (size_t i = 0; i < g.gl_pathc; i++) {
            snprintf(so, sizeof so, "%s/net.so", g.gl_pathv[i]);
            if (is_file(so)) {
                if (count++)
                    text_add(&out, ",");
                describe(&out, g.gl_pathv[i], 0);
            }
        }
        globfree(&g);
    }
    text_add(&out, "]}");
    int rc = emit(&out) < 0 ? 1 : 0;
    free(out.data);
    return rc;
}

/* ------------------------------------------------------------------------------------------------- libraries */

static int is_shared_library_name(const struct dirent *e)
{
    const char *so = strstr(e->d_name, ".so");
    return e->d_name[0] != '.' && so && (so[3] == 0 || so[3] == '.');
}

/* Opens every shared library in the folders as the dynamic loader would for a program (RTLD_NOW: every symbol and
 * symbol version resolved), so a library the app is about to put on the board is known to load there. Libraries
 * of the same folders are found through LD_LIBRARY_PATH, which the app sets for this call. Symbolic links are
 * skipped: the file they point to is checked once. */
static int cmd_check_libs(int count, char **dirs)
{
    text_t out = {0};
    int ok = 0, failed = 0;
    preload_libm();
    for (int i = 0; i < count && !g_stop; i++) {
        struct dirent **names = NULL;
        int n = scandir(dirs[i], &names, is_shared_library_name, alphasort);
        if (n < 0) {
            text_add(&out, "{\"dir\":");
            json_str(&out, dirs[i]);
            text_add(&out, ",\"error\":");
            json_str(&out, strerror(errno));
            text_add(&out, "}");
            emit(&out);
            failed++;
            continue;
        }
        for (int k = 0; k < n; k++) {
            char path[PATH_MAX];
            struct stat st;
            snprintf(path, sizeof path, "%s/%s", dirs[i], names[k]->d_name);
            free(names[k]);
            if (lstat(path, &st) != 0 || !S_ISREG(st.st_mode))
                continue;
            void *handle = dlopen(path, RTLD_NOW | RTLD_LOCAL);
            text_add(&out, "{\"lib\":");
            json_str(&out, path);
            if (handle) {
                ok++;
                dlclose(handle);
                text_add(&out, ",\"ok\":true}");
            } else {
                const char *error = dlerror();
                failed++;
                text_add(&out, ",\"error\":");
                json_str(&out, error ? error : "could not open");
                text_add(&out, "}");
            }
            emit(&out);
        }
        free(names);
    }
    text_addf(&out, "{\"done\":true,\"ok\":%d,\"failed\":%d}", ok, failed);
    emit(&out);
    free(out.data);
    return failed ? 3 : 0;
}

/* ------------------------------------------------------------------------------------------------- arguments */

static const char USAGE[] =
    "usage: topst-runner version\n"
    "       topst-runner monitor [--interval 2] [--once] [--count N]\n"
    "       topst-runner serve --model DIR [--npu 0|1]\n"
    "       topst-runner bench --model DIR [--npu 0|1] [--count 100]\n"
    "       topst-runner soak --model DIR [--npu 0|1] --seconds S [--every 5]\n"
    "       topst-runner models [--root " DEFAULT_ROOT "]\n"
    "       topst-runner check-libs DIR...\n";

typedef struct {
    const char *model, *root;
    int npu, count, once, has_seconds;
    double interval, seconds, every;
} args_t;

static int usage_error(const char *command, const char *message, const char *what)
{
    fprintf(stderr, "%stopst-runner %s: error: %s%s\n", USAGE, command, message, what ? what : "");
    return 2;
}

static int parse_int(const char *s, int *out)
{
    char *end;
    errno = 0;
    long v = strtol(s, &end, 10);
    if (end == s || *end || errno || v < INT_MIN || v > INT_MAX)
        return -1;
    *out = (int)v;
    return 0;
}

static int parse_double(const char *s, double *out)
{
    char *end;
    double v = strtod(s, &end);
    if (end == s || *end || !isfinite(v))
        return -1;
    *out = v;
    return 0;
}

/* --name value or --name=value, as argparse takes them. */
static int parse_args(int argc, char **argv, const char *command, args_t *a)
{
    int run = strcmp(command, "serve") == 0 || strcmp(command, "bench") == 0 || strcmp(command, "soak") == 0;
    for (int i = 2; i < argc; i++) {
        const char *arg = argv[i];
        if (strncmp(arg, "--", 2) != 0)
            return usage_error(command, "unrecognized argument: ", arg);
        char name[64];
        const char *value = NULL, *eq = strchr(arg, '=');
        size_t len = eq ? (size_t)(eq - arg - 2) : strlen(arg + 2);
        if (len >= sizeof name)
            return usage_error(command, "unrecognized argument: ", arg);
        memcpy(name, arg + 2, len);
        name[len] = 0;
        if (strcmp(command, "monitor") == 0 && strcmp(name, "once") == 0 && !eq) {
            a->once = 1;
            continue;
        }
        if (eq)
            value = eq + 1;
        else if (i + 1 < argc)
            value = argv[++i];
        else
            return usage_error(command, "expected a value after --", name);
        int ok;
        if (strcmp(command, "monitor") == 0 && strcmp(name, "interval") == 0)
            ok = parse_double(value, &a->interval) == 0;
        else if (strcmp(command, "monitor") == 0 && strcmp(name, "count") == 0)
            ok = parse_int(value, &a->count) == 0;
        else if (run && strcmp(name, "model") == 0)
            ok = (a->model = value)[0] != 0;
        else if (run && strcmp(name, "npu") == 0)
            ok = parse_int(value, &a->npu) == 0 && (a->npu == 0 || a->npu == 1);
        else if (strcmp(command, "bench") == 0 && strcmp(name, "count") == 0)
            ok = parse_int(value, &a->count) == 0;
        else if (strcmp(command, "soak") == 0 && strcmp(name, "seconds") == 0)
            ok = parse_double(value, &a->seconds) == 0 && (a->has_seconds = 1);
        else if (strcmp(command, "soak") == 0 && strcmp(name, "every") == 0)
            ok = parse_double(value, &a->every) == 0;
        else if (strcmp(command, "models") == 0 && strcmp(name, "root") == 0)
            ok = (a->root = value)[0] != 0;
        else
            return usage_error(command, "unrecognized argument: ", arg);
        if (!ok)
            return usage_error(command, "invalid value for --", name);
    }
    if (run && !a->model)
        return usage_error(command, "the following argument is required: --model", NULL);
    if (strcmp(command, "soak") == 0 && !a->has_seconds)
        return usage_error(command, "the following argument is required: --seconds", NULL);
    return 0;
}

static void on_signal(int sig)
{
    g_signal = sig;
    g_stop = 1;
}

int main(int argc, char **argv)
{
    (void)VERSION_MARKER;

    /* a closed channel is an error of write(), not a signal: the command then cleans up (NPU, busy file) and ends */
    signal(SIGPIPE, SIG_IGN);
    struct sigaction sa;
    memset(&sa, 0, sizeof sa);
    sa.sa_handler = on_signal;
    sigemptyset(&sa.sa_mask);
    sigaction(SIGINT, &sa, NULL);
    sigaction(SIGTERM, &sa, NULL);
    sigaction(SIGHUP, &sa, NULL);

    if (argc < 2) {
        fputs(USAGE, stdout);
        return 2;
    }
    const char *command = argv[1];
    args_t a = {NULL, DEFAULT_ROOT, 0, 0, 0, 0, 2.0, 0, 5.0};
    if (strcmp(command, "version") == 0) {
        if (argc > 2)
            return usage_error(command, "unrecognized argument: ", argv[2]);
        text_t out = {0};
        text_add(&out, g_version);
        int rc = emit(&out) < 0 ? 1 : 0;
        free(out.data);
        return rc;
    }
    if (strcmp(command, "check-libs") == 0) {
        if (argc < 3)
            return usage_error(command, "the following arguments are required: DIR", NULL);
        return cmd_check_libs(argc - 2, argv + 2);
    }
    if (strcmp(command, "monitor") && strcmp(command, "serve") && strcmp(command, "bench") && strcmp(command, "soak")
        && strcmp(command, "models")) {
        fputs(USAGE, strcmp(command, "-h") && strcmp(command, "--help") ? stderr : stdout);
        return 2;
    }
    if (strcmp(command, "bench") == 0)
        a.count = 100;
    int rc = parse_args(argc, argv, command, &a);
    if (rc)
        return rc;
    if (strcmp(command, "monitor") == 0)
        return cmd_monitor(a.interval, a.once, a.count);
    if (strcmp(command, "models") == 0)
        return cmd_models(a.root);
    if (strcmp(command, "serve") == 0)
        rc = cmd_serve(a.model, a.npu);
    else if (strcmp(command, "bench") == 0)
        rc = cmd_bench(a.model, a.npu, a.count);
    else
        rc = cmd_soak(a.model, a.npu, a.seconds, a.every);
    return g_signal ? 130 : rc;
}
