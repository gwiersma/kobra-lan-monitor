"""Prints where the squashfs image starts in an AppImage, so it can be unpacked without running it.

An AppImage is an ELF runtime followed by a squashfs image; the squashfs starts right after the
ELF's section header table.
"""
import struct
import sys

with open(sys.argv[1], "rb") as file:
    header = file.read(64)
if header[:4] != b"\x7fELF" or header[4] != 2 or header[5] != 1:
    sys.exit("not a 64-bit little-endian ELF")
section_headers, = struct.unpack_from("<Q", header, 0x28)
entry_size, entries = struct.unpack_from("<HH", header, 0x3A)
print(section_headers + entry_size * entries)
