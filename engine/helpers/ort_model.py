"""Writes the model file ONNX Runtime runs on the board (docs/design.md section 11, "ONNX Runtime으로 쓰기").

    python ort_model.py --toolkit <toolkit root> --out <json> --model <model.onnx> [--staged <compiled.onnx>]
                        --code-dir <compiler output folder>
                        (--layers-json <read_enlight.json> | --layers <file> | --dump-dir <folder>)
                        --onnx-out <name_npu.onnx> [--name <name>] [--producer <app version>] [--sdk <version>]
                        [--ssd-variance <centre> <size>]
                        [--sample-in <input.ia.bin> --sample-out <sample_input.bin>]
                        [--dump <INT8 dump folder> --expect-out <sample_output.npz>]

The file it writes computes what --model computes, under the same output names:

    a picture: uint8 [1, height, width, 3], RGB, the size of the model's input, under the name of the model's input
      -> one EPContext operator holding the compiled network (npu_cmd.bin, quantized_network.bin and what an
         execution provider has to know about them). TelechipsNDolphinExecutionProvider runs it on the NPU. Its
         outputs are the NPU's output tensors exactly as they lie in NPU memory:
         int8 [1, height, width, channels padded to a multiple of 32]
      -> per NPU output: Slice (drop the padding), Transpose and Reshape (the shape the tensor has in the model),
         DequantizeLinear (to float)
      -> the operators of --model behind the NPU's outputs, unchanged: ONNX Runtime's CPU provider runs them

--staged is the file the toolkit compiled, when the app cut it out of --model (same operator and tensor names).
Which operator an NPU output belongs to comes from the toolkit's layer names, as in gen_tail.py.

--ssd-variance: the two numbers the network was converted with when the toolkit's own SSD post-processing was attached
(converter.py --add-detection-post-process <.anchor> --variance <centre> <size>; 0.125 0.125 when none was given). The
converter multiplies them into the network: the NPU output that holds the boxes, [1, boxes, 4], is the model's tensor
times (centre, centre, size, size), because the toolkit's post-processing then needs no variances of its own. Seen
with mb2-ssd-lite and 0.1 0.2 (2026-12-07): the float model gives 10 times and 5 times what the NPU output says, and
the toolkit's boxes are those of the NPU values without variances. The written file therefore divides that output by
the variances again (one Mul behind its DequantizeLinear), so that the operators behind it get the model's own values.
Without this the model's own box arithmetic would apply the variances a second time. A model where it is not clear
which output holds the boxes is refused (reason "boxes").

--sample-in/--sample-out: the NPU input of a check picture (input.ia.bin of an INT8 dump, every row padded to a
multiple of 16 bytes) rewritten as the bytes the written model takes.
--dump/--expect-out: the outputs for that picture, computed on the PC from the dump's NPU output bytes through
the operators of the written file and stored as one numpy file (arrays output_0, output_1, ... in the order of the
model's outputs): what ONNX Runtime has to give on the board for the same picture.

Uses onnx from <runtime>/extras/onnx and never imports enlight.
"""
import hashlib
import json
import os
import re
import struct
import sys

from _common import parser, run

EP_NAME = "TelechipsNDolphinExecutionProvider"
CONTEXT_OP = "EPContext"
CONTEXT_DOMAIN = "com.microsoft"
META_SCHEMA = "ndolphin-epctx-meta/2"
NOTES_TAG = "ndolphin-epctx/2"
PICTURE_FORMAT = "rgb8"

# Operators of the compiled file that lie behind the NPU's outputs. The toolkit saw them, so it may have put them into
# an NPU layer, left them to its own post-processing or dropped them. Running one of these on the CPU is right in
# every case: it only moves values, doing it twice changes nothing, or no NPU layer can contain it. So is running an
# operator that has a layer of its own in the quantized network: what the toolkit merges into the layer in front of
# it has none. (Where it was seen, convolution + Clip, the merged layer even carries the name of its last operator,
# so the NPU output found by name is the right tensor anyway; the rule does not rely on that.)
MOVING = ("Flatten", "Reshape", "Squeeze", "Unsqueeze", "Transpose", "Identity", "Dropout")
REPEATABLE = ("Relu", "Clip")
NEVER_ON_THE_NPU = ("Softmax", "LogSoftmax")
LAYER_NAME = re.compile(r"^[^_]+_\d+__(.*)$")       # <Kind>_<n>__<operator name>


def refused(reason, text):
    """A TailError that also says, in one word, what kind of problem it is (the app words it for the user)."""
    import tail_graph as tg
    error = tg.TailError(text)
    error.reason = reason
    return error


def _onnx():
    if "onnx" not in sys.modules:
        from _common import add_onnx_path
        add_onnx_path()
    import onnx
    return onnx


def _sha256(data):
    return hashlib.sha256(data).hexdigest()


# ------------------------------------------------------------------------------------- the compiled network

class Compiled(object):
    """What the compiler output says about a network."""

    def __init__(self, code_dir):
        import tail_graph as tg
        for name in ("network.h", "network_buf.txt", "npu_cmd.bin", "quantized_network.bin"):
            if not os.path.isfile(os.path.join(code_dir, name)):
                raise tg.TailError("the compiler output has no %s" % name)
        header = os.path.join(code_dir, "network.h")
        self.outputs = tg.read_network_header(header)
        self.input, self.name, picture = tg.read_network_input(header)
        self.channels, self.height, self.width = picture
        self.buffers = {}
        with open(os.path.join(code_dir, "network_buf.txt"), encoding="utf-8", errors="replace") as fp:
            for line in fp:
                parts = line.split()
                if len(parts) == 2:
                    self.buffers[parts[0]] = int(parts[1], 16)
        missing = [key for key in ("CODE", "WGHT", "WORK", "IACT", "OACT") if key not in self.buffers]
        if missing:
            raise tg.TailError("network_buf.txt does not give %s" % ", ".join(missing))
        if self.channels != 3:
            raise refused("input", "the network takes pictures with %d channels, only RGB pictures (3) are supported"
                          % self.channels)
        # every row of the picture starts at a multiple of 16 bytes (what the toolkit's own input dump shows)
        self.row_bytes = (self.width * self.channels + 15) // 16 * 16
        if self.input.size != self.row_bytes * self.height or self.buffers["IACT"] != self.input.size:
            raise tg.TailError("the input buffer of the network (%d bytes) is not %d rows of %d bytes"
                               % (self.buffers["IACT"], self.height, self.row_bytes))
        for tensor in self.outputs:
            if tensor.offset + tensor.size > self.buffers["OACT"]:
                raise tg.TailError("the NPU output %s does not fit the output buffer" % tensor.name)
            if tensor.size != tensor.dims[2] * tensor.dims[3] * tensor.padded_channels:
                raise tg.TailError("the NPU output %s holds %d bytes, which is not height x width x padded channels"
                                   % (tensor.name, tensor.size))
        with open(os.path.join(code_dir, "npu_cmd.bin"), "rb") as fp:
            self.cmd = fp.read()
        with open(os.path.join(code_dir, "quantized_network.bin"), "rb") as fp:
            self.weights = fp.read()
        if len(self.cmd) != self.buffers["CODE"] or len(self.weights) != self.buffers["WGHT"]:
            raise tg.TailError("npu_cmd.bin (%d bytes) and quantized_network.bin (%d bytes) do not have the sizes "
                               "network_buf.txt gives" % (len(self.cmd), len(self.weights)))


def context_blob(meta, cmd, weights):
    """The bytes the EPContext operator carries: a 32-byte header, the description (JSON), the NPU command stream and
    the weights, the last two at multiples of 64 bytes. Little endian; the numbers of the header are
    magic "NDEP", container version 1, the three lengths, flags 0 and two reserved zeros."""
    text = json.dumps(meta, sort_keys=True, separators=(",", ":"), ensure_ascii=True).encode("ascii")
    cmd_at = (32 + len(text) + 63) // 64 * 64
    weights_at = cmd_at + (len(cmd) + 63) // 64 * 64
    blob = bytearray(weights_at + len(weights))
    blob[0:32] = struct.pack("<4sIIIIIII", b"NDEP", 1, len(text), len(cmd), len(weights), 0, 0, 0)
    blob[32:32 + len(text)] = text
    blob[cmd_at:cmd_at + len(cmd)] = cmd
    blob[weights_at:weights_at + len(weights)] = weights
    return bytes(blob)


def read_context_blob(blob):
    """The parts of a context blob: (description, command stream, weights). The reverse of context_blob."""
    import tail_graph as tg
    if len(blob) < 32:
        raise tg.TailError("the context is shorter than its header")
    magic, version, meta_len, cmd_len, weights_len, flags, _, _ = struct.unpack("<4sIIIIIII", blob[:32])
    if magic != b"NDEP" or version != 1:
        raise tg.TailError("the context does not start with NDEP version 1")
    cmd_at = (32 + meta_len + 63) // 64 * 64
    weights_at = cmd_at + (cmd_len + 63) // 64 * 64
    if weights_at + weights_len != len(blob):
        raise tg.TailError("the context is %d bytes, its header says %d" % (len(blob), weights_at + weights_len))
    meta = json.loads(blob[32:32 + meta_len].decode("ascii"))
    return meta, blob[cmd_at:cmd_at + cmd_len], blob[weights_at:weights_at + weights_len]


# ------------------------------------------------------------------------------------------- the two models

def _shape(value_info):
    """The static shape of a tensor, or None when it is not known or not fixed."""
    tensor = value_info.type.tensor_type
    if not value_info.type.HasField("tensor_type") or not tensor.HasField("shape"):
        return None
    dims = []
    for d in tensor.shape.dim:
        if not d.HasField("dim_value"):
            return None
        dims.append(int(d.dim_value))
    return dims


def _known_sizes(value_info):
    """The shape of a tensor with None for every size that is not fixed, or None when even the rank is unknown."""
    tensor = value_info.type.tensor_type
    if not value_info.type.HasField("tensor_type") or not tensor.HasField("shape"):
        return None
    return [int(d.dim_value) if d.HasField("dim_value") else None for d in tensor.shape.dim]


def shape_from_npu(known, tensor, operator):
    """The shape of an NPU output's tensor when the model file does not fix it (old files compute the size of a
    Reshape while they run): the sizes the file does give, the batch as 1 and the rest from what the NPU holds.
    None when that does not settle it."""
    _, channels, height, width = tensor.dims
    if known is None:
        flat = operator.op_type in ("Gemm", "MatMul", "Flatten", "Reshape", "Squeeze")
        return [1, channels] if height == 1 and width == 1 and flat else [1, channels, height, width]
    sizes = list(known)
    if sizes and sizes[0] is None:
        sizes[0] = 1
    if sizes.count(None) == 1:
        rest = 1
        for s in sizes:
            rest *= s if s is not None else 1
        total = channels * height * width
        if rest > 0 and total % rest == 0:
            sizes[sizes.index(None)] = total // rest
    return sizes if None not in sizes else None


def _real_inputs(graph):
    initial = set(t.name for t in graph.initializer)
    return [i for i in graph.input if i.name not in initial]


def _reads(node, onnx):
    """Every tensor a node reads: its inputs and what its subgraphs (If, Loop, Scan) take from outside."""
    names = [i for i in node.input if i]
    for a in node.attribute:
        if a.type == onnx.AttributeProto.GRAPH:
            graphs = [a.g]
        elif a.type == onnx.AttributeProto.GRAPHS:
            graphs = list(a.graphs)
        else:
            continue
        for g in graphs:
            known = set(i.name for i in g.input) | set(t.name for t in g.initializer)
            for inner in g.node:
                names.extend(i for i in _reads(inner, onnx) if i not in known)
                known.update(o for o in inner.output if o)
    return names


def _label(node):
    return "%s (%s)" % (node.name, node.op_type) if node.name else node.op_type


def static_shapes(model, picture_shape):
    """The model's input, and what is known about its tensors with the input fixed to the size the NPU takes:
    static shapes (None when not fixed), element types, and shapes with None for the sizes that are not fixed."""
    onnx = _onnx()
    from onnx import shape_inference
    import tail_graph as tg
    inputs = _real_inputs(model.graph)
    if len(inputs) != 1:
        raise refused("input", "the model has %d inputs, only models with one input are supported" % len(inputs))
    declared = inputs[0].type.tensor_type
    if declared.elem_type != onnx.TensorProto.FLOAT:
        raise refused("input", "the input of the model is not float32")
    dims = list(declared.shape.dim) if declared.HasField("shape") else []
    if len(dims) != 4 or any(d.HasField("dim_value") and d.dim_value != want for d, want in zip(dims, picture_shape)):
        said = "x".join(str(d.dim_value) if d.HasField("dim_value") else "?" for d in dims) or "no size"
        raise refused("input", "the input of the model (%s) is not the picture the network was compiled for (%s)"
                      % (said, "x".join(str(s) for s in picture_shape)))
    saved = onnx.TypeProto()
    saved.CopyFrom(inputs[0].type)
    try:
        del declared.shape.dim[:]
        for size in picture_shape:
            declared.shape.dim.add().dim_value = size
        try:                            # data_prop follows the Shape -> Gather -> Concat chains exporters leave
            inferred = shape_inference.infer_shapes(model, data_prop=True)
        except Exception:
            try:
                inferred = shape_inference.infer_shapes(model)
            except Exception:           # a convenience: tensors that carry their shapes in the file still have them
                inferred = model
        shapes, types, known = {}, {}, {}
        for vi in list(inferred.graph.value_info) + list(inferred.graph.input) + list(inferred.graph.output):
            shapes[vi.name] = _shape(vi)
            known[vi.name] = _known_sizes(vi)
            types[vi.name] = vi.type.tensor_type.elem_type
    finally:
        inputs[0].type.CopyFrom(saved)
    return inputs[0], shapes, types, known


def cut_tensors(staged_graph, npu_outputs, layers):
    """Which tensor of the compiled model each NPU output holds: {tensor name: (NpuTensor, operator)}, and the names
    of the NPU outputs no operator was found for."""
    import tail_graph as tg
    by_name = {}
    for node in staged_graph.node:
        if node.name:
            by_name.setdefault(tg.sanitized(node.name), []).append(node)
    operators = tg.layer_operators(npu_outputs, layers)
    cut, unmatched = {}, []
    for tensor in npu_outputs:
        nodes = by_name.get(operators[tensor.name], []) if tensor.name in operators else []
        produced = [o for o in nodes[0].output if o] if len(nodes) == 1 else []
        if len(produced) != 1 or produced[0] in cut:
            unmatched.append(tensor.name)
            continue
        cut[produced[0]] = (tensor, nodes[0])
    return cut, unmatched


class Behind(object):
    """The part of a model behind the NPU's outputs: what has to run on the CPU to get the model's outputs."""

    def __init__(self, graph, cut, shapes, input_name):
        import numpy as np
        import tail_graph as tg
        onnx = _onnx()
        produced = {o: n for n in graph.node for o in n.output if o}
        initial = set(t.name for t in graph.initializer)

        # what depends on the picture without passing an NPU output: the NPU's own work
        front = set([input_name])
        for node in graph.node:
            if any(i in front for i in _reads(node, onnx)):
                front.update(o for o in node.output if o and o not in cut)

        keep, self.used, self.folded, self.constants = set(), set(), {}, set()
        missing = []
        seen, stack = set(), [(o.name, None) for o in graph.output]
        while stack:
            name, reader = stack.pop()
            if name in seen:
                continue
            seen.add(name)
            if name in cut:
                self.used.add(name)
                continue
            if name in initial:
                self.constants.add(name)
                continue
            node = produced.get(name)
            if node is not None and node.op_type == "Shape" and shapes.get(node.input[0]) is not None:
                # the size of a tensor is fixed even when its values are the NPU's business
                attrs = dict((a.name, a.i) for a in node.attribute if a.name in ("start", "end"))
                dims = shapes[node.input[0]]
                self.folded[name] = np.array(dims[attrs.get("start", 0):attrs.get("end", len(dims))], dtype=np.int64)
                continue
            if node is None or name in front:
                missing.append((name, node, reader))
                continue
            if id(node) not in keep:
                keep.add(id(node))
                stack.extend((i, node) for i in _reads(node, onnx))
        if missing:
            said = []
            for name, node, reader in missing:
                what = "the picture itself" if node is None else "what %s produces" % _label(node)
                said.append(what if reader is None else "%s (read by %s)" % (what, _label(reader)))
            raise refused("not-handed-over", "the model's outputs also need %s, which the NPU does not hand over"
                          % "; ".join(sorted(set(said))[:4]))
        self.nodes = [n for n in graph.node if id(n) in keep]       # a model file lists operators in running order
        self.depends = set(self.used)                               # what changes with the picture
        for node in self.nodes:
            if any(i in self.depends for i in _reads(node, onnx)):
                self.depends.update(o for o in node.output if o)

    def compiled_too(self, staged_graph):
        """The operators behind the NPU's outputs that the toolkit compiled as well (they are in the staged file) and
        that work on the picture's values."""
        compiled = set(o for n in staged_graph.node for o in n.output if o)
        return [n for n in self.nodes
                if any(o in compiled for o in n.output) and any(o in self.depends for o in n.output)]


# ---------------------------------------------------------------------------------------- the written model

def layout(shape, tensor):
    """How the bytes of an NPU tensor (1 x height x width x padded channels) become the tensor of the given shape:
    (channels to keep, whether the channels move to the front). Checked element by element against
    tail_graph.npu_offsets, the layout the board code of the app is built on."""
    import numpy as np
    import tail_graph as tg
    try:
        offsets = tg.npu_offsets(shape, tensor)
    except tg.TailError as error:
        raise refused("layout", str(error))
    _, _, height, width = tensor.dims
    pad = tensor.padded_channels
    rest = list(shape[1:])
    if len(rest) == 3:
        candidates = [(rest[0], True)]
    elif len(rest) == 2:
        candidates = [(rest[0], True), (rest[1], False)]
    else:
        candidates = [(rest[0], False)]
    index = np.arange(height * width * pad, dtype=np.int64).reshape(1, height, width, pad)
    for count, to_front in candidates:
        if count > pad:
            continue
        got = index[..., :count]
        if to_front:
            got = got.transpose(0, 3, 1, 2)
        if got.size == offsets.size and np.array_equal(got.reshape(shape), offsets):
            return count, to_front
    raise refused("layout", "cannot write the layout of the NPU output %s %s as %s"
                  % (tensor.name, tensor.dims, "x".join(str(s) for s in shape)))


class Writer(object):
    """Collects the operators and constants this helper adds, with names the model does not use yet."""

    def __init__(self, model, opset):
        self.opset = opset
        self.nodes, self.initializers, self.value_infos = [], [], []
        self.taken = set(n.name for n in model.graph.node) | set(t.name for t in model.graph.initializer)
        for node in model.graph.node:
            self.taken.update(node.input)
            self.taken.update(node.output)
        self.taken.update(i.name for i in model.graph.input)

    def name(self, wanted):
        name, n = wanted, 1
        while name in self.taken:
            n += 1
            name = "%s_%d" % (wanted, n)
        self.taken.add(name)
        return name

    def constant(self, wanted, array):
        from onnx import numpy_helper
        name = self.name(wanted)
        self.initializers.append(numpy_helper.from_array(array, name))
        return name

    def node(self, op, inputs, outputs, wanted, **attributes):
        from onnx import helper
        self.nodes.append(helper.make_node(op, inputs, outputs, name=self.name(wanted), **attributes))

    def from_npu_memory(self, raw, target, tensor, shape, times=None):
        """The operators that turn the int8 tensor `raw` (NPU memory order) into the float tensor `target`.
        `times`: numbers along the last axis the float values are multiplied with (see --ssd-variance)."""
        import numpy as np
        import tail_graph as tg
        onnx = _onnx()
        if times is not None:
            model_values = target
            target = self.name("npu/" + tensor.name + "/dequantized")
        count, to_front = layout(shape, tensor)
        _, _, height, width = tensor.dims
        base = "npu/" + tensor.name
        current, now = raw, [1, height, width, tensor.padded_channels]
        if count != now[3]:
            kept = self.name(base + "/kept")
            if self.opset >= 10:
                self.node("Slice", [current, self.constant(base + "/starts", np.array([0], dtype=np.int64)),
                                    self.constant(base + "/ends", np.array([count], dtype=np.int64)),
                                    self.constant(base + "/axes", np.array([3], dtype=np.int64))],
                          [kept], base + "/Slice")
            else:
                self.node("Slice", [current], [kept], base + "/Slice", starts=[0], ends=[count], axes=[3])
            current, now = kept, [1, height, width, count]
        if to_front:
            moved = self.name(base + "/moved")
            self.node("Transpose", [current], [moved], base + "/Transpose", perm=[0, 3, 1, 2])
            current, now = moved, [1, count, height, width]
        if now != list(shape):
            shaped = self.name(base + "/shaped")
            self.node("Reshape", [current, self.constant(base + "/shape", np.array(shape, dtype=np.int64))],
                      [shaped], base + "/Reshape")
            current = shaped
        # the board's arithmetic is (byte + zero point) / scale, with the scale as network.h prints it (4 decimals)
        if not tensor.scale > 0:
            raise refused("scale", "network.h gives the scale %s for the NPU output %s: the values this model produces "
                                   "are too large for the scale to be written down" % (tensor.scale, tensor.name))
        if not -128 <= -tensor.zero_point <= 127:
            raise refused("scale", "the zero point %d of the NPU output %s does not fit 8 bits"
                          % (tensor.zero_point, tensor.name))
        scale = np.array(1.0 / tensor.scale, dtype=np.float32)
        if self.opset >= 10:
            self.node("DequantizeLinear",
                      [current, self.constant(base + "/scale", scale),
                       self.constant(base + "/zero_point", np.array(-tensor.zero_point, dtype=np.int8))],
                      [target], base + "/DequantizeLinear")
        else:
            number = self.name(base + "/number")
            self.node("Cast", [current], [number], base + "/Cast", to=onnx.TensorProto.FLOAT)
            if tensor.zero_point:
                shifted = self.name(base + "/shifted")
                self.node("Add", [number, self.constant(base + "/zero_point", np.array(tensor.zero_point, dtype=np.float32))],
                          [shifted], base + "/Add")
                number = shifted
            self.node("Mul", [number, self.constant(base + "/scale", scale)], [target], base + "/Mul")
        if times is not None:
            self.node("Mul", [target, self.constant(base + "/without_variance", np.array(times, dtype=np.float32))],
                      [model_values], base + "/WithoutVariance")


def boxes_output(used, shapes, variance):
    """The NPU output the toolkit multiplied the SSD variances into, and what gives the model's values back:
    (tensor name, [1/centre, 1/centre, 1/size, 1/size]), or (None, None) when the variances change nothing."""
    centre, size = variance
    if not (centre > 0 and size > 0):
        raise refused("boxes", "the SSD variances %s %s are not positive numbers" % (centre, size))
    if centre == 1 and size == 1:
        return None, None
    rows = [name for name in used if len(shapes[name]) == 3 and shapes[name][0] == 1]
    boxes = [name for name in rows if shapes[name][2] == 4]
    if len(used) != 2 or len(rows) != 2 or len(boxes) != 1 or shapes[rows[0]][1] != shapes[rows[1]][1]:
        raise refused("boxes", "the toolkit multiplied the SSD variances into the NPU output that holds the boxes, and "
                               "which one that is is only known for a model with one [1, boxes, 4] output next to one "
                               "[1, boxes, values] output (the NPU outputs here: %s)"
                      % ", ".join("%s %s" % (name, shapes[name]) for name in used))
    return boxes[0], [1.0 / centre, 1.0 / centre, 1.0 / size, 1.0 / size]


def write_model(args, result):
    import tail_graph as tg
    onnx = _onnx()
    from onnx import helper, numpy_helper

    compiled = Compiled(args.code_dir)
    picture_shape = [1, compiled.channels, compiled.height, compiled.width]
    model = onnx.load(args.model, load_external_data=True)
    same = not args.staged or os.path.abspath(args.staged) == os.path.abspath(args.model)
    staged = model if same else onnx.load(args.staged, load_external_data=False)
    opset = max([o.version for o in model.opset_import if o.domain in ("", "ai.onnx")] or [0])
    if opset < 7:
        raise tg.TailError("the model uses operator set %d, operator set 7 or newer is needed" % opset)
    original_input, shapes, types, known = static_shapes(model, picture_shape)

    layers = tg.layer_names(args.layers, args.layers_json, args.dump_dir)
    cut, unmatched = cut_tensors(staged.graph, compiled.outputs, layers)
    in_model = set(o for n in model.graph.node for o in n.output)
    for name in cut:
        if name not in in_model:
            raise tg.TailError("the compiled model and the model do not share the tensor %s" % name)
    try:
        behind = Behind(model.graph, cut, shapes, original_input.name)
    except tg.TailError as error:
        if unmatched:
            raise refused("no-operator", "%s (no operator of the model was found for the NPU outputs %s)"
                          % (error, ", ".join(unmatched)))
        raise
    compiled_too = behind.compiled_too(staged.graph)
    own_layer = set(m.group(1) for m in (LAYER_NAME.match(full) for full in layers) if m)
    doubtful = [n for n in compiled_too if n.op_type not in MOVING + REPEATABLE + NEVER_ON_THE_NPU
                and not (n.name and tg.sanitized(n.name) in own_layer)]
    if doubtful:
        raise refused("compiled-behind",
                      "the toolkit compiled %s together with the part the NPU runs, but the operator lies behind the "
                      "NPU's outputs and has no layer of its own: it is not known whether the NPU output already "
                      "contains it" % ", ".join(_label(n) for n in doubtful[:4]))

    used = sorted(behind.used, key=lambda name: cut[name][0].index)
    if not used:
        raise tg.TailError("no output of the model depends on what the NPU computes")
    title = args.name or os.path.splitext(os.path.basename(args.model))[0]
    writer = Writer(model, opset)
    raw_names, described = [], []
    for name in used:
        tensor, operator = cut[name]
        if shapes.get(name) is None:
            shapes[name] = shape_from_npu(known.get(name), tensor, operator)
        if shapes[name] is None:
            raise refused("layout", "the size of what %s produces is not fixed in the model file" % _label(operator))
        if types.get(name, onnx.TensorProto.FLOAT) != onnx.TensorProto.FLOAT:
            raise tg.TailError("what %s produces is not float32" % _label(operator))
    boxes, times_back = boxes_output(used, shapes, args.ssd_variance) if args.ssd_variance else (None, None)
    for name in used:
        tensor, operator = cut[name]
        shape = shapes[name]
        raw = writer.name("npu/" + tensor.name)
        raw_names.append(raw)
        memory = [1, tensor.dims[2], tensor.dims[3], tensor.padded_channels]
        writer.value_infos.append(helper.make_tensor_value_info(raw, onnx.TensorProto.INT8, memory))
        described.append({"name": raw, "tensor": tensor.name, "offset": tensor.offset, "bytes": tensor.size,
                          "shape": memory})
        result["npuOutputs"].append({"npu": tensor.name, "tensor": name, "operator": operator.name, "shape": shape,
                                     "memory": memory, "offset": tensor.offset, "bytes": tensor.size,
                                     "scale": tensor.scale, "zeroPoint": tensor.zero_point})
        if name == boxes:
            result["npuOutputs"][-1]["variance"] = list(args.ssd_variance)

    buffers = {"code": compiled.buffers["CODE"], "weights": compiled.buffers["WGHT"], "work": compiled.buffers["WORK"],
               "input": compiled.buffers["IACT"], "output": compiled.buffers["OACT"]}
    meta = {
        "schema": META_SCHEMA,
        "producer": {"name": "TOPST Toolkit", "version": args.producer or "", "sdk": args.sdk or ""},
        "network": {"name": compiled.name, "buffers": buffers},
        "input": {"name": original_input.name, "format": PICTURE_FORMAT, "width": compiled.width,
                  "height": compiled.height, "channels": compiled.channels, "row_bytes": compiled.row_bytes,
                  "bytes": compiled.input.size},
        "outputs": described,
        "files": {"npu_cmd.bin": {"bytes": len(compiled.cmd), "sha256": _sha256(compiled.cmd)},
                  "quantized_network.bin": {"bytes": len(compiled.weights), "sha256": _sha256(compiled.weights)}},
    }
    blob = context_blob(meta, compiled.cmd, compiled.weights)
    digest = _sha256(blob)
    attributes = {"main_context": 1, "embed_mode": 1, "ep_cache_context": blob, "source": EP_NAME,
                  "partition_name": title, "notes": "%s sha256=%s" % (NOTES_TAG, digest[:16])}
    if args.sdk:
        attributes["ep_sdk_version"] = args.sdk
    writer.nodes.append(helper.make_node(CONTEXT_OP, [original_input.name], raw_names,
                                         name=writer.name("npu/" + CONTEXT_OP), domain=CONTEXT_DOMAIN, **attributes))
    for name, raw in zip(used, raw_names):
        writer.from_npu_memory(raw, name, cut[name][0], shapes[name], times_back if name == boxes else None)

    nodes = writer.nodes + list(behind.nodes)
    initializers = writer.initializers + [t for t in model.graph.initializer if t.name in behind.constants]
    for name, value in sorted(behind.folded.items()):
        initializers.append(numpy_helper.from_array(value, name))
    outputs = []
    for declared in model.graph.output:
        info = onnx.ValueInfoProto()
        info.CopyFrom(declared)
        shape = shapes.get(declared.name)
        if shape is not None and info.type.HasField("tensor_type"):
            del info.type.tensor_type.shape.dim[:]
            for size in shape:
                info.type.tensor_type.shape.dim.add().dim_value = size
        outputs.append(info)
    picture = helper.make_tensor_value_info(original_input.name, onnx.TensorProto.UINT8,
                                            [1, compiled.height, compiled.width, compiled.channels])
    graph = helper.make_graph(nodes, title, [picture], outputs, initializer=initializers, value_info=writer.value_infos)
    imports = [o for o in model.opset_import]
    if not any(o.domain == CONTEXT_DOMAIN for o in imports):
        imports.append(helper.make_opsetid(CONTEXT_DOMAIN, 1))
    written = helper.make_model(graph, opset_imports=imports, producer_name="TOPST Toolkit",
                                producer_version=args.producer or "")
    written.ir_version = max(model.ir_version, 4)       # from 4 on, constants need not be listed as inputs
    written.doc_string = ("Written by TOPST Toolkit for %s. Input: an RGB picture as uint8 [1, %d, %d, 3]. "
                          "Outputs: those of %s."
                          % (EP_NAME, compiled.height, compiled.width, os.path.basename(args.model)))
    written.metadata_props.extend(model.metadata_props)
    written.functions.extend(model.functions)

    result["check"] = check(written)
    if result["check"]["problem"]:
        raise tg.TailError("the written model is not a valid model file: %s" % result["check"]["problem"])
    data = written.SerializeToString()
    with open(args.onnx_out, "wb") as fp:
        fp.write(data)

    used_npu = set(cut[name][0].name for name in used)
    result.update({
        "onnxOut": os.path.abspath(args.onnx_out),
        "bytes": len(data),
        "sha256": _sha256(data),
        "name": title,
        "opset": opset,
        "input": {"name": original_input.name, "type": "uint8", "format": PICTURE_FORMAT,
                  "shape": [1, compiled.height, compiled.width, compiled.channels], "modelShape": picture_shape},
        "outputs": [{"name": o.name, "shape": shapes.get(o.name), "type": _type_name(o.type.tensor_type.elem_type)}
                    for o in model.graph.output],
        "unusedNpuOutputs": [t.name for t in compiled.outputs if t.name not in used_npu],
        "cpu": {"ops": len([n for n in behind.nodes if n.op_type != "Constant"]),
                "opTypes": sorted(set(n.op_type for n in behind.nodes if n.op_type != "Constant")),
                "compiledToo": [_label(n) for n in compiled_too]},
        "context": {"schema": META_SCHEMA, "bytes": len(blob), "sha256": digest, "network": compiled.name,
                    "buffers": buffers, "rowBytes": compiled.row_bytes},
    })
    return compiled, written, used, cut


def _type_name(elem_type):
    """An ONNX element type as a Python program sees it in an output's dtype: float32, int64 ..."""
    onnx = _onnx()
    import numpy as np
    from onnx import mapping
    known = mapping.TENSOR_TYPE_TO_NP_TYPE.get(elem_type)
    return np.dtype(known).name if known is not None else onnx.TensorProto.DataType.Name(elem_type).lower()


def check(model):
    """The model checker of onnx on the written file: {"checked": bool, "problem": text or None, "note": text}."""
    onnx = _onnx()
    from onnx import checker, defs
    newest = defs.onnx_opset_version()
    opset = max([o.version for o in model.opset_import if o.domain in ("", "ai.onnx")] or [0])
    if model.ir_version > onnx.IR_VERSION or opset > newest:
        return {"checked": False, "problem": None,
                "note": "the model is newer (format %d, operator set %d) than this checker knows (%d, %d)"
                        % (model.ir_version, opset, onnx.IR_VERSION, newest)}
    try:
        checker.check_model(model)
    except Exception as error:
        text = str(error).strip()
        return {"checked": True, "problem": text.splitlines()[0] if text else type(error).__name__, "note": ""}
    return {"checked": True, "problem": None, "note": ""}


# ------------------------------------------------------------------------------------------ the check picture

def write_sample(compiled, source, target):
    """input.ia.bin (rows padded to 16 bytes) -> the bytes the written model takes (height x width x 3)."""
    import numpy as np
    import tail_graph as tg
    raw = np.fromfile(source, dtype=np.uint8)
    if raw.size != compiled.input.size:
        raise tg.TailError("%s holds %d bytes, the network takes %d"
                           % (os.path.basename(source), raw.size, compiled.input.size))
    rows = raw.reshape(compiled.height, compiled.row_bytes)
    picture = np.ascontiguousarray(rows[:, :compiled.width * compiled.channels])
    picture.tofile(target)
    return {"file": os.path.abspath(target), "bytes": int(picture.size), "sha256": _sha256(picture.tobytes())}


def run_written(written, npu_bytes):
    """Runs a written model with numpy; the EPContext operator hands out npu_bytes {output name: bytes}.
    Returns the outputs in order. Raises TailError for an operator the PC side cannot compute."""
    import numpy as np
    import tail_graph as tg
    onnx = _onnx()
    from onnx import numpy_helper
    opset = max([o.version for o in written.opset_import if o.domain in ("", "ai.onnx")] or [13])
    known = {t.name: numpy_helper.to_array(t) for t in written.graph.initializer}
    memory = {vi.name: _shape(vi) for vi in written.graph.value_info}
    for node in written.graph.node:
        if node.op_type == CONTEXT_OP and node.domain == CONTEXT_DOMAIN:
            for name in node.output:
                known[name] = np.frombuffer(npu_bytes[name], dtype=np.int8).reshape(memory[name])
            continue
        attrs = tg._attributes(node, onnx)
        inputs = [known[i] if i else None for i in node.input]
        if node.op_type == "DequantizeLinear":      # ONNX Runtime: (x - zero point) * scale, in float32
            shifted = inputs[0].astype(np.int32) - np.int32(inputs[2])
            values = [(shifted.astype(np.float32) * np.float32(inputs[1])).astype(np.float32)]
        elif node.op_type == "Constant":
            value = attrs.get("value")
            if value is None:
                for key in ("value_float", "value_int", "value_floats", "value_ints"):
                    if key in attrs:
                        value = np.array(attrs[key], dtype=np.float32 if "float" in key else np.int64)
            if value is None:
                raise tg.TailError("a Constant of a kind the PC check does not know")
            values = [np.asarray(value)]
        else:
            values = tg.run_node(node.op_type, attrs, inputs, opset, len(node.output))
        for name, value in zip(node.output, values):
            if name:
                known[name] = value
    return [np.asarray(known[o.name]) for o in written.graph.output]


def write_expected(written, used, cut, dump, target):
    import numpy as np
    import tail_graph as tg
    context = [n for n in written.graph.node if n.op_type == CONTEXT_OP and n.domain == CONTEXT_DOMAIN][0]
    npu_bytes = {}
    for raw_name, name in zip(context.output, used):
        tensor = cut[name][0]
        found = tg.dump_file(dump, tensor)
        if found is None:
            raise tg.TailError("the dump %s has no file for the NPU output %s" % (os.path.basename(dump), tensor.name))
        with open(found, "rb") as fp:
            data = fp.read()
        if len(data) != tensor.size:
            raise tg.TailError("%s holds %d bytes, network.h says %d" % (os.path.basename(found), len(data), tensor.size))
        npu_bytes[raw_name] = data
    outputs = [np.ascontiguousarray(array) for array in run_written(written, npu_bytes)]
    with open(target, "wb") as fp:
        np.savez(fp, **dict(("output_%d" % i, array) for i, array in enumerate(outputs)))
    listed = []
    for i, (declared, array) in enumerate(zip(written.graph.output, outputs)):
        numbers = array.reshape(-1).astype(np.float64)
        listed.append({"index": i, "name": declared.name, "shape": list(array.shape), "type": str(array.dtype),
                       "min": float(np.nanmin(numbers)) if numbers.size else 0.0,
                       "max": float(np.nanmax(numbers)) if numbers.size else 0.0,
                       "argmax": int(np.nanargmax(numbers)) if numbers.size else 0,
                       "first": [float(v) for v in numbers[:8]]})
    return {"file": os.path.abspath(target), "bytes": os.path.getsize(target), "picture": os.path.basename(os.path.normpath(dump)),
            "outputs": listed}


def main(args):
    import tail_graph as tg

    result = {"ok": False, "problems": [], "reason": None, "model": os.path.abspath(args.model), "npuOutputs": [],
              "sample": None, "expected": None, "expectedProblem": None}
    try:
        compiled, written, used, cut = write_model(args, result)
        if args.sample_in:
            result["sample"] = write_sample(compiled, args.sample_in, args.sample_out)
    except tg.TailError as error:
        result["problems"].append(str(error))
        result["reason"] = getattr(error, "reason", "other")
        return result
    if args.dump:
        try:
            result["expected"] = write_expected(written, used, cut, args.dump, args.expect_out)
        except tg.TailError as error:       # the file is written; only the values to compare with are missing
            result["expectedProblem"] = str(error)
    result["ok"] = True
    return result


if __name__ == "__main__":
    ap = parser(__doc__)
    ap.add_argument("--model", required=True)
    ap.add_argument("--staged")
    ap.add_argument("--code-dir", required=True)
    ap.add_argument("--layers")
    ap.add_argument("--layers-json")
    ap.add_argument("--dump-dir")
    ap.add_argument("--onnx-out", required=True)
    ap.add_argument("--name")
    ap.add_argument("--producer")
    ap.add_argument("--sdk")
    ap.add_argument("--ssd-variance", nargs=2, type=float, metavar=("CENTRE", "SIZE"))
    ap.add_argument("--sample-in")
    ap.add_argument("--sample-out")
    ap.add_argument("--dump")
    ap.add_argument("--expect-out")
    parsed = ap.parse_args()
    if not parsed.layers and not parsed.layers_json and not parsed.dump_dir:
        ap.error("give --layers-json, --layers or --dump-dir")
    if bool(parsed.sample_in) != bool(parsed.sample_out):
        ap.error("--sample-in and --sample-out go together")
    if bool(parsed.dump) != bool(parsed.expect_out):
        ap.error("--dump and --expect-out go together")
    raise SystemExit(run(main, parsed))
