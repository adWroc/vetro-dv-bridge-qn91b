"""Only a fully linked self-contained ARM Thumb .text resource is accepted."""
import pathlib, struct, sys
b = pathlib.Path(sys.argv[1]).read_bytes()
assert b[:6] == b'\x7fELF\x01\x01'
assert struct.unpack_from('<HH', b, 16) == (2, 40)
assert struct.unpack_from('<I', b, 24)[0] == 0x10001, 'Wrong Thumb entrypoint'
shoff = struct.unpack_from('<I', b, 32)[0]
shent, shnum, shstrndx = struct.unpack_from('<HHH', b, 46)
sections = [struct.unpack_from('<10I', b, shoff + i*shent) for i in range(shnum)]
st = sections[shstrndx]; strings = b[st[4]:st[4]+st[5]]
text = None
for s in sections:
    n = strings[s[0]:strings.index(0,s[0])].decode()
    assert not (s[1] in (4,9) and s[5]), f'Relocation: {n}'
    if n == '.text':
        assert text is None and s[3] == 0x10000 and s[2] & 4 and not s[2] & 1
        text = b[s[4]:s[4]+s[5]]
    else:
        assert not (s[2] & 2 and s[5]), f'Unexpected allocated section: {n}'
assert text is not None and 128 <= len(text) <= 2880 and len(text)%2 == 0
pathlib.Path(sys.argv[2]).write_bytes(text)
print('Verified flat ARM Thumb continuous text:',len(text),'bytes')
