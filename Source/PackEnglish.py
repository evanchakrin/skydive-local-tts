"""Build-time only, with Python 3.10+. Takes original Kokoro INT8 v1.1 directory
and new output directory. Keeps the first three style tables and updates only the
related ONNX speaker metadata. No Python components are used at runtime.
"""
import hashlib
import shutil
import sys
from pathlib import Path

def varint(b, i):
    v, n = 0, 0
    while True:
        x = b[i]
        i += 1
        v |= (x & 127) << n
        if x < 128:
            return v, i
        n += 7
        if n > 64:
            raise ValueError("Invalid varint")

def number(v):
    return bytes([v]) if v < 128 else bytes([128 | (v & 127)]) + number(v >> 7)

def field(tag, b):
    return number(tag * 8 + 2) + number(len(b)) + b

def entries(b):
    i = 0
    while i < len(b):
        a = i
        tag, i = varint(b, i)
        if tag % 8 == 2:
            size, start = varint(b, i)
            i = start + size
        elif tag % 8 == 0:
            start = i
            _, i = varint(b, i)
        else:
            raise ValueError("Unexpected ModelProto wire type")
        if i > len(b):
            raise ValueError("Truncated model")
        yield tag >> 3, b[start:i], b[a:i]

def model(src, dst):
    original = memoryview(src.read_bytes())
    changed = set()
    graph = None
    with dst.open('wb') as f:
        for tag, value, raw in entries(original):
            if tag == 7:
                graph = hashlib.sha256(value).digest()
            if tag == 14:
                kv = {k: v.tobytes().decode() for k, v, _ in entries(value)}
                k, v = kv[1], kv[2]
                if k == 'n_speakers':
                    assert v == "103"
                    v = "3"
                elif k in ('speaker_names', 'id2speaker', 'speaker2id'):
                    assert len(v.split(',')) == 103
                    v = ','.join(v.split(',')[:3])
                    assert all(x in v for x in ['af_maple', 'af_sol', 'bf_vale'])
                else:
                    f.write(raw)
                    continue
                changed.add(k)
                raw = field(14, field(1,k.encode()) + field(2,v.encode()))
            f.write(raw)
    assert len(changed) == 4 and graph
    del original
    check = [hashlib.sha256(b).digest() for t,b,_ in entries(memoryview(dst.read_bytes())) if t == 7]
    if check != [graph]:
        raise ValueError("The computation graph or weights changed")
    print('Unchanged graph and weights, SHA256',graph.hex())

def pack(src,dst):
    dst.mkdir(exist_ok=True,parents=True)
    model(src/'model.int8.onnx',dst/'model.int8.onnx')
    size = 510*256*4
    assert (src/'voices.bin').stat().st_size == 103*size
    with (src/'voices.bin').open('rb') as f:
        (dst/'voices.bin').write_bytes(f.read(3*size))
    # This Kokoro vocabulary lacks eSpeak's US rhotic schwa. Alias it to
    # the model's nearest central vowel instead of silently dropping the sound.
    tokens=(src/'tokens.txt').read_text(encoding='utf-8')
    assert 'ɜ 87' in tokens and 'ɚ ' not in tokens
    (dst/'english.txt').write_bytes((tokens.rstrip()+'\nɚ 87\n').encode('utf-8'))
    for name in ['LICENSE', 'README.md', 'espeak-ng-data/phondata',
                 'espeak-ng-data/phonindex', 'espeak-ng-data/phontab',
                 'espeak-ng-data/intonations', 'espeak-ng-data/en_dict',
                 'espeak-ng-data/lang/gmw/en', 'espeak-ng-data/lang/gmw/en-US']:
        (dst/name).parent.mkdir(exist_ok=True,parents=True)
        shutil.copyfile(src/name,dst/name)

if __name__ == '__main__':
    pack(Path(sys.argv[1]),Path(sys.argv[2]))
