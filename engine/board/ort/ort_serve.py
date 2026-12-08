"""TOPST Toolkit board page: runs one model with ONNX Runtime on a TOPST AI-G board (보드 › 실행, 실행 방법 "ONNX Runtime").

Our own code. The app sends this file to /tmp on the board whenever it starts such a run, and starts it with the
Python it installed there (보드 › 유틸리티). Nothing of it is installed on the board.

    python3 ort_serve.py --model FILE_npu.onnx --library LIBRARY.so [--packages DIR] [--npu 0|1]
                         [--task class|obj|unknown] [--classes N] [--conf 0.5] [--iou 0.5]
                         [--work /tmp/topst-ort] [--state /tmp/topst-runner]

--packages is the folder ONNX Runtime and numpy are in (/opt/topst-toolkit/ort): it goes to the front of Python's
path, so the versions the app installed are the ones that run, whatever else the board's Python has.

It speaks the protocol of the app's own runner (topst-runner serve, engine/board/topst_runner.c), so the app drives
the two the same way:

    stdin    frames: a 16-byte header, little endian: "TPF1", seq, length, kind (uint32 each), then `length` bytes.
             kind 0 = one picture, RGB, 8 bits per channel, exactly width x height of the model, rows packed;
             kind 1 = stop.
    stdout   JSON lines: {"ready": true, ...} once the model is loaded, one line per frame, {"done": true, ...}.
             A problem is {"error": text, "stage": word}, with "seq" when it is about one frame.

The model is the file the app writes as "ONNX Runtime용 모델", opened the way the app tells its users to open it
(InferenceSession with the provider): the NPU runs its front, ONNX Runtime's CPU provider what is behind the NPU's
outputs, on one thread. The app's Python registers the provider's library as onnxruntime is imported; where an install
from before that did not, this file registers --library itself.

A frame line
    run    ms the model took (InferenceSession.run)
    ms     of that, the NPU's operator          cpu    the rest of the run: what the CPU computed behind the NPU
    post   ms this file needed to turn the model's outputs into boxes or a class (not part of the model)
    wall   ms from the picture's arrival to the result
    objs   [[x1, y1, x2, y2, class number, score], ...] in the pixels of the model's input, best first; classes are
           counted from 1 (0 is the background's place), as the runner counts them      -- a detector this file knows
    cls    the class with the largest value, counted from 0, and "score", that value    -- a classifier

How the NPU's share is known. ONNX Runtime says how long each operator took only through its profiler, and the
profiler costs time itself (measured on the board: 0.3 ms a run for mobilenetv2, 3 ms for yolov8m). So it is on only
while the model is loaded: the model runs a black picture three times, the profile gives the time of the NPU's
operator (the mean of the second and third run), and profiling ends before the first frame. `ms` is that one value
for every frame: the NPU's time does not depend on the picture (on the board, mobilenetv2: 1.46 ms with a photograph,
1.45 ms with a black picture). `run` is measured for every frame, without the profiler, and `cpu` is `run` less `ms`.
The three runs also warm the model up, so the first frame is not slower than the others.

Boxes and classes. The model gives what the original model gave, not boxes. For the screen this file turns the
outputs it knows into boxes: [1, 4 + classes, cells] (YOLOv8 and later: centre x, centre y, width, height, then a
value per class) and the pair [1, boxes, 4] + [1, boxes, 1 + classes] (SSD: corners from 0 to 1, softmax values with
the background first). Every (cell, class) at or above --conf is a candidate; of candidates of one class that overlap
by more than --iou the best stays. [1, boxes, 6] (x1, y1, x2, y2, score, class from 0: the models that pick their boxes
themselves, Ultralytics' YOLO26 and YOLOv10 and its exports with nms=True) gives the rows at or above --conf as they
are. Other outputs are reported without boxes ("type": "none").

Usage data (telemetry). ONNX Runtime 1.32 and newer send usage data to Microsoft unless ORT_DISABLE_TELEMETRY is 1
when they start; this file sets it before it imports onnxruntime, whatever the caller did.
"""
import argparse
import json
import os
import struct
import sys
import time

VERSION = "2"                            # 2: [1, boxes, 6] read as boxes (2026-12-09)
PROVIDER = "TelechipsNDolphinExecutionProvider"
REGISTRATION = "ndolphin"
MAGIC = b"TPF1"
STATE_DIR = "/tmp/topst-runner"         # the runner's folder: its `monitor` reads how busy each NPU is from there
WORK_DIR = "/tmp/topst-ort"             # where the profile of the first runs is written (and removed again)
MAX_FRAME_BYTES = 64 << 20
CALIBRATION_RUNS = 3
MAX_CANDIDATES = 4000                    # per frame, the best ones: bounds the time of a threshold near zero
MAX_REPORTED = 1000                      # as the runner


class Stop(Exception):
    """The run cannot go on; the line that says why has been sent."""


class Channel(object):
    """The app's end of the connection: frames in, JSON lines out. Nothing else may write into it, so whatever
    else writes to standard output (a print, a library) goes to standard error, which the app keeps for its log."""

    def __init__(self):
        self.inp = sys.stdin.buffer
        self.out = os.fdopen(os.dup(1), "wb", buffering=0)
        os.dup2(2, 1)
        sys.stdout = sys.stderr

    def say(self, line):
        self.out.write((json.dumps(line, separators=(",", ":")) + "\n").encode("utf-8"))

    def fail(self, stage, text, seq=None):
        line = {} if seq is None else {"seq": seq}
        line["error"] = text
        line["stage"] = stage
        self.say(line)

    def read(self, count):
        """Exactly `count` bytes, or None when the app closed the connection."""
        data = self.inp.read(count)
        return data if len(data) == count else None


class Busy(object):
    """How long the NPU worked, for the runner's `monitor` (the graphs of 보드 › 상태): the total in microseconds,
    written about once a second in the runner's own format."""

    def __init__(self, folder, npu):
        self.folder = folder
        self.path = os.path.join(folder, "npu%d.json" % npu)
        self.busy_us = 0
        self.frames = 0
        self.written = 0.0

    def add(self, ms):
        self.busy_us += int(ms * 1000)
        self.frames += 1
        now = time.time()
        if now - self.written >= 1.0:
            self.write(now)

    def write(self, now):
        try:
            os.makedirs(self.folder, exist_ok=True)
            with open(self.path + ".tmp", "w") as fp:
                fp.write('{"busyUs": %d, "frames": %d, "t": %.6f, "pid": %d}' % (self.busy_us, self.frames, now, os.getpid()))
            os.replace(self.path + ".tmp", self.path)
        except OSError:
            pass                        # the graph misses a point; the run goes on
        self.written = now

    def remove(self):
        for path in (self.path, self.path + ".tmp"):
            try:
                os.remove(path)
            except OSError:
                pass


# ------------------------------------------------------------------------------------------ boxes and classes

def overlap_filter(np, boxes, scores, limit):
    """Indices of the boxes that stay, best first: a box goes when a better one overlaps it by more than `limit`."""
    order = scores.argsort()[::-1]
    x1, y1, x2, y2 = boxes[:, 0], boxes[:, 1], boxes[:, 2], boxes[:, 3]
    area = np.maximum(x2 - x1, 0) * np.maximum(y2 - y1, 0)
    keep = []
    while order.size:
        best, rest = order[0], order[1:]
        keep.append(int(best))
        if not rest.size:
            break
        w = np.minimum(x2[best], x2[rest]) - np.maximum(x1[best], x1[rest])
        h = np.minimum(y2[best], y2[rest]) - np.maximum(y1[best], y1[rest])
        inter = np.maximum(w, 0) * np.maximum(h, 0)
        union = area[best] + area[rest] - inter
        order = rest[inter <= limit * union]
    return keep


def pick(np, boxes, scores, classes, iou):
    """Candidates [n, 4] / [n] / [n] (classes from 0) -> the frame's "objs": per class, without the overlapping ones."""
    if scores.size > MAX_CANDIDATES:
        best = scores.argsort()[::-1][:MAX_CANDIDATES]
        boxes, scores, classes = boxes[best], scores[best], classes[best]
    found = []
    # not np.unique: numpy 2.5 on the board takes 0.28 s the first time it is called (measured 2026-12-07), and that
    # would be the first picture's time
    for number in sorted(set(classes.tolist())):
        of = np.nonzero(classes == number)[0]
        for index in overlap_filter(np, boxes[of], scores[of], iou):
            k = of[index]
            found.append((float(scores[k]), int(number) + 1, boxes[k]))
    found.sort(key=lambda item: -item[0])
    return [[round(float(b[0]), 2), round(float(b[1]), 2), round(float(b[2]), 2), round(float(b[3]), 2), number, round(score, 4)]
            for score, number, b in found[:MAX_REPORTED]]


class Classifier(object):
    type, decode = "class", "largest"

    def __call__(self, np, outputs):
        values = outputs[0].reshape(-1)
        best = int(values.argmax())
        return {"cls": best, "score": round(float(values[best]), 4)}


class YoloV8(object):
    """[1, 4 + classes, cells]: centre x, centre y, width, height, then a value from 0 to 1 per class."""
    type, decode = "obj", "yolo-v8"

    def __init__(self, width, height, conf, iou):
        self.size, self.conf, self.iou = (width, height), conf, iou
        self.scale = None               # the boxes are in pixels (1) or from 0 to 1 (the picture's size)

    @staticmethod
    def fits(shapes, classes):
        if len(shapes) != 1 or len(shapes[0]) != 3 or shapes[0][0] != 1:
            return False
        rows, cells = shapes[0][1], shapes[0][2]
        return rows >= 5 and cells > rows and (not classes or rows == 4 + classes)

    def check(self, np, outputs):
        """Whether the values are what this decoder reads (asked once, with any picture: every cell has a box)."""
        p = outputs[0][0]
        if not (np.isfinite(p).all() and p[4:].min() >= -1e-3 and p[4:].max() <= 1 + 1e-3):
            return False
        far = float(np.abs(p[:4]).max())
        self.scale = (1.0, 1.0) if far > 2.0 else (float(self.size[0]), float(self.size[1]))
        return True

    def __call__(self, np, outputs):
        p = outputs[0][0]
        values = p[4:]
        cells = np.nonzero(values.max(axis=0) >= self.conf)[0]
        if not cells.size:
            return {"objs": []}
        values = values[:, cells]
        classes, at = np.nonzero(values >= self.conf)
        scores = values[classes, at]
        cx, cy, w, h = (p[k, cells[at]] for k in range(4))
        sx, sy = self.scale
        boxes = np.stack([(cx - w / 2) * sx, (cy - h / 2) * sy, (cx + w / 2) * sx, (cy + h / 2) * sy], axis=1)
        return {"objs": pick(np, boxes, scores, classes, self.iou)}


class Ssd(object):
    """[1, boxes, 4] (corners, 0 to 1) and [1, boxes, 1 + classes] (softmax, the background first)."""
    type, decode = "obj", "ssd"

    def __init__(self, width, height, conf, iou, boxes_at, values_at):
        self.size, self.conf, self.iou = (width, height), conf, iou
        self.boxes_at, self.values_at = boxes_at, values_at

    @staticmethod
    def places(shapes, names, classes):
        """(index of the boxes, index of the values), or None when the outputs are not this pair."""
        if len(shapes) != 2 or any(len(s) != 3 or s[0] != 1 for s in shapes) or shapes[0][1] != shapes[1][1]:
            return None
        four = [k for k in (0, 1) if shapes[k][2] == 4]
        if len(four) == 2:              # three classes and the background: the names have to tell
            four = [k for k in (0, 1) if "box" in names[k].lower() or "loc" in names[k].lower()]
        if len(four) != 1:
            return None
        boxes_at, values_at = four[0], 1 - four[0]
        columns = shapes[values_at][2]
        if columns < 2 or (classes and columns != classes + 1):
            return None
        return boxes_at, values_at

    def check(self, np, outputs):
        boxes, values = outputs[self.boxes_at][0], outputs[self.values_at][0]
        if not (np.isfinite(boxes).all() and np.isfinite(values).all()):
            return False
        if values.min() < -1e-3 or float(np.abs(values.sum(axis=1) - 1).max()) > 1e-2:
            return False                # not softmax over the background and the classes
        ordered = (boxes[:, 2] >= boxes[:, 0]) & (boxes[:, 3] >= boxes[:, 1])
        return float(ordered.mean()) > 0.99 and float(np.abs(boxes).max()) <= 4.0

    def __call__(self, np, outputs):
        boxes, values = outputs[self.boxes_at][0], outputs[self.values_at][0][:, 1:]
        at, classes = np.nonzero(values >= self.conf)
        if not at.size:
            return {"objs": []}
        w, h = self.size
        found = boxes[at] * np.array([w, h, w, h], dtype=boxes.dtype)
        return {"objs": pick(np, found, values[at, classes], classes, self.iou)}


class EndToEnd(object):
    """[1, boxes, 6]: x1, y1, x2, y2, the score and the class (from 0). The model picked the boxes itself, best first,
    so nothing overlaps that should not: only --conf applies."""
    type, decode = "obj", "end2end"

    def __init__(self, width, height, conf, classes):
        self.size, self.conf, self.classes = (width, height), conf, classes
        self.scale = None               # the boxes are in pixels (1) or from 0 to 1 (the picture's size)

    @staticmethod
    def fits(shapes):
        return len(shapes) == 1 and len(shapes[0]) == 3 and shapes[0][0] == 1 and shapes[0][1] >= 1 and shapes[0][2] == 6

    def check(self, np, outputs):
        """Whether the values are what this decoder reads: scores from 0 to 1, whole class numbers the model has."""
        p = outputs[0][0]
        if not np.isfinite(p).all():
            return False
        scores, numbers = p[:, 4], p[:, 5]
        if scores.min() < -1e-3 or scores.max() > 1 + 1e-3:
            return False
        if numbers.min() < 0 or float(np.abs(numbers - np.round(numbers)).max()) > 1e-3:
            return False
        if self.classes and numbers.max() > self.classes - 1 + 1e-3:
            return False
        far = float(np.abs(p[:, :4]).max())
        self.scale = (1.0, 1.0) if far > 2.0 else (float(self.size[0]), float(self.size[1]))
        return True

    def __call__(self, np, outputs):
        p = outputs[0][0]
        rows = p[p[:, 4] >= self.conf]
        if not rows.shape[0]:
            return {"objs": []}
        rows = rows[np.argsort(-rows[:, 4], kind="stable")][:MAX_REPORTED]
        sx, sy = self.scale
        return {"objs": [[round(float(r[0]) * sx, 2), round(float(r[1]) * sy, 2), round(float(r[2]) * sx, 2), round(float(r[3]) * sy, 2),
                          int(round(float(r[5]))) + 1, round(float(r[4]), 4)] for r in rows]}


class Nothing(object):
    """Outputs this file cannot read: the frame is timed, nothing is found in it."""
    type, decode = "none", None

    def __call__(self, np, outputs):
        return {}


def reader_for(task, shapes, names, classes, width, height, conf, iou):
    """What turns the model's outputs into a frame's result; `Nothing` when the layout is not one this file knows."""
    if any(s is None for s in shapes):
        return Nothing()
    if task == "class":
        sizes = [d for d in shapes[0] if d != 1]
        if len(shapes) == 1 and len(sizes) == 1 and sizes[0] >= 2 and (not classes or sizes[0] == classes):
            return Classifier()
    elif task == "obj":
        if YoloV8.fits(shapes, classes):
            return YoloV8(width, height, conf, iou)
        if EndToEnd.fits(shapes):
            return EndToEnd(width, height, conf, classes)
        places = Ssd.places(shapes, names, classes)
        if places:
            return Ssd(width, height, conf, iou, places[0], places[1])
    return Nothing()


# ------------------------------------------------------------------------------------------ the model

def static_shape(shape):
    """A list of ints, or None when a dimension is not fixed."""
    return [int(d) for d in shape] if all(isinstance(d, int) and not isinstance(d, bool) and d > 0 for d in shape) else None


def npu_time(events, runs):
    """ms the NPU's operator took in one run, from ONNX Runtime's profile of `runs` runs: the mean without the first
    run. None when the profile does not show the same number of such operators for every run."""
    took = [e.get("dur", 0) / 1000.0 for e in events
            if e.get("cat") == "Node" and str(e.get("name", "")).endswith("_kernel_time")
            and (e.get("args") or {}).get("provider") == PROVIDER]
    if runs < 2 or not took or len(took) % runs:
        return None
    per_run = len(took) // runs
    sums = [sum(took[k * per_run:(k + 1) * per_run]) for k in range(runs)]
    return sum(sums[1:]) / (runs - 1)


def end_profile(session):
    """Ends ONNX Runtime's profiling and gives the profile's events (None when there is none). No file stays: an
    ended profile is read and removed here, and a session that ends without this call would write one."""
    try:
        path = session.end_profiling()
    except Exception:
        return None
    if not path:
        return None                     # ended before
    try:
        with open(path, encoding="utf-8") as fp:
            return json.load(fp)
    except (OSError, ValueError):
        return None
    finally:
        try:
            os.remove(path)
        except OSError:
            pass


def forget_profiles(prefix):
    """Removes what ONNX Runtime wrote for a session that never opened (it names the file <prefix>_<time>.json)."""
    folder, start = os.path.split(prefix)
    try:
        names = os.listdir(folder)
    except OSError:
        return
    for name in names:
        if name.startswith(start + "_"):
            try:
                os.remove(os.path.join(folder, name))
            except OSError:
                pass


def open_model(args, channel):
    """The session, loaded, measured and warm; raises Stop after saying why not."""
    if not os.path.isfile(args.model):
        channel.fail("files", "the model file is not on the board: %s" % args.model)
        raise Stop()
    if not os.path.isfile(args.library):
        channel.fail("provider", "the NPU execution provider's library is not on the board: %s" % args.library)
        raise Stop()
    os.environ["ORT_DISABLE_TELEMETRY"] = "1"
    os.environ.setdefault("OPENBLAS_NUM_THREADS", "1")      # numpy starts three more threads otherwise
    os.environ.setdefault("OMP_NUM_THREADS", "1")
    if args.packages and os.path.isdir(args.packages):
        sys.path.insert(0, args.packages)
    try:
        import numpy as np
        import onnxruntime as ort
    except Exception as error:      # ImportError, or a library the board cannot load
        channel.fail("runtime", "%s: %s" % (type(error).__name__, error))
        raise Stop()
    try:
        # the app's Python registers the provider as onnxruntime is imported (telechips_ndolphin_ep 0.4.0 and newer);
        # with an install from before, it is registered here
        if not any(device.ep_name == PROVIDER for device in ort.get_ep_devices()):
            ort.register_execution_provider_library(REGISTRATION, args.library)
    except Exception as error:
        channel.fail("provider", str(error))
        raise Stop()

    options = ort.SessionOptions()
    options.intra_op_num_threads = 1
    options.inter_op_num_threads = 1
    options.log_severity_level = 3
    try:
        os.makedirs(args.work, exist_ok=True)
        profiled = os.access(args.work, os.W_OK)
    except OSError:
        profiled = False                # no place for the profile: the frames are timed as a whole
    prefix = os.path.join(args.work, "profile-%d" % os.getpid())
    if profiled:
        options.enable_profiling = True     # for the three runs below only
        options.profile_file_prefix = prefix
    started = time.perf_counter()
    try:
        session = ort.InferenceSession(args.model, sess_options=options, providers=[(PROVIDER, {"npu": str(args.npu)})])
    except Exception as error:
        forget_profiles(prefix)
        channel.fail("load", str(error))
        raise Stop()
    load_ms = (time.perf_counter() - started) * 1e3

    try:
        if PROVIDER not in session.get_providers():
            channel.fail("npu", "ONNX Runtime did not give this model to the NPU (providers: %s)" % ", ".join(session.get_providers()))
            raise Stop()
        inputs = session.get_inputs()
        shape = static_shape(inputs[0].shape) if len(inputs) == 1 else None
        if shape is None or len(shape) != 4 or shape[0] != 1 or shape[3] != 3 or inputs[0].type != "tensor(uint8)":
            channel.fail("input", "the model does not take one RGB picture (inputs: %s)"
                         % ", ".join("%s %s %s" % (i.name, i.type, i.shape) for i in inputs))
            raise Stop()
        height, width = shape[1], shape[2]
        feeds = {inputs[0].name: np.zeros(shape, dtype=np.uint8)}
        try:
            for _ in range(CALIBRATION_RUNS):
                outputs = session.run(None, feeds)
        except Exception as error:
            channel.fail("run", str(error))
            raise Stop()
        events = end_profile(session)
        npu_ms = npu_time(events, CALIBRATION_RUNS) if events else None     # None: the frames are timed as a whole
        outs = session.get_outputs()
        read = reader_for(args.task, [static_shape(o.shape) for o in outs], [o.name for o in outs], args.classes,
                          width, height, args.conf, args.iou)
        try:
            if hasattr(read, "check") and not read.check(np, outputs):
                read = Nothing()        # the shapes fit, the values do not: no boxes rather than wrong ones
            read(np, outputs)           # once here, so that the first frame's `post` is like the others
        except Exception:
            read = Nothing()
    except BaseException:
        end_profile(session)
        del session
        raise
    ready = {"ready": True, "version": "ort-serve " + VERSION, "npu": args.npu, "w": width, "h": height, "type": read.type,
             "runtime": getattr(ort, "__version__", ""), "load": round(load_ms, 1)}
    if read.decode:
        ready["decode"] = read.decode
    if npu_ms is not None:
        ready["npuMs"] = round(npu_ms, 3)
    channel.say(ready)
    return np, session, inputs[0].name, shape, read, npu_ms


def serve(args, channel):
    np, session, name, shape, read, npu_ms = open_model(args, channel)
    size = shape[1] * shape[2] * shape[3]
    busy = Busy(args.state, args.npu)
    frames = 0
    try:
        while True:
            header = channel.read(16)
            if header is None:
                break
            magic, seq, length, kind = struct.unpack("<4sIII", header)
            if magic != MAGIC:
                channel.fail("frame", "frame header")
                return 1
            if length > MAX_FRAME_BYTES:
                channel.fail("frame", "a frame of %d bytes is too large" % length, seq)
                return 1
            payload = channel.read(length) if length else b""
            if payload is None or kind == 1:
                break
            arrived = time.perf_counter()
            if length != size:
                channel.fail("input", "a picture of %d bytes; the model takes %d (%d x %d, RGB)" % (length, size, shape[2], shape[1]), seq)
                continue
            picture = np.frombuffer(payload, dtype=np.uint8).reshape(shape)
            try:
                started = time.perf_counter()
                outputs = session.run(None, {name: picture})
                run_ms = (time.perf_counter() - started) * 1e3
            except Exception as error:
                channel.fail("run", str(error), seq)
                continue
            started = time.perf_counter()
            try:
                found = read(np, outputs)
            except Exception as error:      # values this file did not expect: the frame is timed, nothing is found
                found = {"note": "%s: %s" % (type(error).__name__, error)}
            done = time.perf_counter()
            line = {"seq": seq, "ms": round(run_ms if npu_ms is None else npu_ms, 3)}
            if npu_ms is not None:
                line["cpu"] = round(max(0.0, run_ms - npu_ms), 3)
            line["run"] = round(run_ms, 3)
            line["post"] = round((done - started) * 1e3, 3)
            line["wall"] = round((done - arrived) * 1e3, 3)
            line.update(found)
            channel.say(line)
            frames += 1
            busy.add(run_ms if npu_ms is None else npu_ms)
        channel.say({"done": True, "frames": frames})
        return 0
    finally:
        busy.remove()
        del session                     # gives the NPU back before the process ends


def main():
    parser = argparse.ArgumentParser(description="TOPST Toolkit: one model with ONNX Runtime, frames in on stdin")
    parser.add_argument("--model", required=True)
    parser.add_argument("--library", required=True)
    parser.add_argument("--packages")
    parser.add_argument("--npu", type=int, choices=(0, 1), default=0)
    parser.add_argument("--task", choices=("class", "obj", "unknown"), default="unknown")
    parser.add_argument("--classes", type=int, default=0)
    parser.add_argument("--conf", type=float, default=0.5)
    parser.add_argument("--iou", type=float, default=0.5)
    parser.add_argument("--work", default=WORK_DIR)
    parser.add_argument("--state", default=STATE_DIR)
    args = parser.parse_args()
    channel = Channel()
    try:
        return serve(args, channel)
    except Stop:
        return 1
    except BrokenPipeError:
        return 0                        # the app went away


if __name__ == "__main__":
    sys.exit(main())
