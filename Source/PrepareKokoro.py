"""Split the pinned English Kokoro model for local CPU and DirectML execution.

Build step only. Reuse the installed weights without fetching an ONNX toolchain.
The small protobuf reader is deliberately specific to the exact model below.
"""
import hashlib
import sys
import tempfile
from collections import defaultdict
from pathlib import Path

from PackEnglish import entries, field, number

ENGLISH_SHA256 = "04cd915d873d98cf737eef4b7bbe65e2a44bd13a22181cf98f5116602206d703"
# Each frame contains 512 features and a pitch value. Style is per utterance.
BRIDGE = {
    "/decoder/generator/LeakyRelu_output_0": (1, 512, "frames"),
    "/Slice_2_output_0": (1, 128),
    "/If_output_0": (1, "frames"),
}


def integer(tag, value):
    return number(tag * 8) + number(value)


def read_node(data):
    fields = defaultdict(list)
    for key, value, _ in entries(data):
        fields[key].append(value)
    return ([bytes(x).decode() for x in fields[1]],
            [bytes(x).decode() for x in fields[2]],
            bytes(fields[4][0]).decode(), fields[5])


def node(op, inputs, output, attributes=()):
    raw = b"".join(field(1, x.encode()) for x in inputs)
    raw += field(2, output.encode()) + field(3, ("Reader_" + output).encode()) + field(4, op.encode())
    return field(1, raw + b"".join(field(5, a) for a in attributes))


def float_input(name, shape):
    dims = b"".join(field(1, integer(1, n) if isinstance(n, int) else field(2, n.encode()))
                    for n in shape)
    tensor = integer(1, 1) + field(2, dims)
    return field(11, field(1, name.encode()) + field(2, field(1, tensor)))


def pack_output():
    # sherpa-onnx returns a flat float buffer per utterance. The helper reads
    # the callback lengths before unpacking each buffer. This is not PCM.
    shape = integer(1, 1) + integer(2, 7) + integer(7, (1 << 64) - 1) + field(8, b"flat")
    yield field(5, shape)
    parts = []
    for i, name in enumerate(BRIDGE):
        parts.append("part" + str(i))
        yield node("Reshape", [name, "flat"], parts[-1])
    axis = field(1, b"axis") + integer(3, 0) + integer(20, 2)
    yield node("Concat", parts, "audio", [axis])


def write_model(model, graph, path):
    with path.open("wb") as out:
        for tag, _, raw in entries(model):
            if tag == 7:
                out.write(number(7 * 8 + 2) + number(sum(map(len, graph))))
                out.writelines(graph)
            else:
                out.write(raw)


def split(model, target):
    graph = next(v for k, v, _ in entries(model) if k == 7)
    nodes = [read_node(v) for k, v, _ in entries(graph) if k == 1]
    producer = {out: i for i, (_, outs, _, _) in enumerate(nodes) for out in outs}
    consumers = defaultdict(set)
    for i, (inputs, _, _, _) in enumerate(nodes):
        for name in inputs:
            consumers[name].add(i)

    def dependencies(overrides):
        pending, used, names = ["audio"], set(), set()
        while pending:
            name = pending.pop()
            if not name or name in names:
                continue
            names.add(name)
            if name in BRIDGE or name not in producer:
                continue
            i = producer[name]
            used.add(i)
            pending.extend(overrides.get(i, nodes[i][0]))
        return used, names

    original, _ = dependencies({})
    front = set(range(len(nodes))) - original
    # The style quantizer feeds both graphs. Keep constants referenced inside
    # control-flow subgraphs, which need not appear in top-level input lists.
    shared = {i for i in original if nodes[i][2] == "Constant" or
              any(consumers[o] & front for o in nodes[i][1])}
    front.update(shared)
    replacements, inputs_for = {}, {}
    for i in original:
        ins, outputs, op, attrs = nodes[i]
        if op != "ConvInteger":
            continue
        # Replace activation quantization + integer convolution + rescaling
        # with a float convolution. The original compressed weights and scales
        # remain on disk. The runtime dequantizes each weight tensor once.
        quant = nodes[producer[ins[0]]]
        cast, = consumers[outputs[0]]
        scale, = consumers[nodes[cast][1][0]]
        weight = ins[1].removesuffix("_quantized")
        if (quant[2], nodes[cast][2], nodes[scale][2]) != ("DynamicQuantizeLinear", "Cast", "Mul"):
            raise ValueError("Unexpected vocoder convolution")
        inputs_for[scale] = [quant[0][0], ins[1], weight + "_scale", ins[3]]
        decoded = weight + "_decoded"
        replacements[scale] = (
            node("DequantizeLinear", inputs_for[scale][1:], decoded) +
            node("Conv", [quant[0][0], decoded], nodes[scale][1][0], attrs)
        )
    back, names = dependencies(inputs_for)
    if len(replacements) != 51 or not replacements.keys() <= back or not BRIDGE.keys() <= names:
        raise ValueError("Unexpected Kokoro graph layout")

    first, second = [], []
    index = -1
    for tag, value, raw in entries(graph):
        if tag == 1:
            index += 1
            if index in front:
                first.append(raw)
            if index in back:
                second.append(replacements.get(index, raw))
        elif tag == 5:
            key = next(bytes(v).decode() for k, v, _ in entries(value) if k == 8)
            if key in names:
                second.append(raw)
            if key not in names or consumers[key] & front:
                first.append(raw)
        elif tag == 11:
            first.append(raw)
        elif tag == 12:
            first.append(raw)
            if next(bytes(v) for k, v, _ in entries(value) if k == 1) == b"audio":
                second.append(raw)
        elif tag != 13:  # Discard stale intermediate shape annotations.
            first.append(raw)
            second.append(raw)
    first.extend(pack_output())
    second.extend(float_input(key, shape) for key, shape in BRIDGE.items())
    write_model(model, first, target / "acoustic.onnx")
    write_model(model, second, target / "vocoder.onnx")


def prepare(folder):
    model = memoryview((folder / "model.int8.onnx").read_bytes())
    if hashlib.sha256(model).hexdigest() != ENGLISH_SHA256:
        raise ValueError("Expected the verified English Kokoro INT8 v1.1 package")
    with tempfile.TemporaryDirectory(dir=folder) as temp:
        split(model, Path(temp))
        for name in ("acoustic.onnx", "vocoder.onnx"):
            (Path(temp) / name).replace(folder / name)
    print("Prepared the local acoustic model and vocoder.")


if __name__ == "__main__":
    prepare(Path(__file__).resolve().parents[1] / "Speech" / "Kokoro")
