#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
mkdir -p build
command -v clang >/dev/null
command -v ld.lld >/dev/null
cat > build/trial-entry.ld <<'LINK'
ENTRY(qn91b_trial)
SECTIONS {
  . = 0x10000;
  .text : { KEEP(*(.text.entry)) *(.text*) *(.rodata*) }
  /DISCARD/ : { *(.ARM.exidx*) *(.ARM.extab*) *(.eh_frame*) *(.comment*) }
}
LINK
# ABI 20: continuous single reusable USERPTR, bounded exact metadata cache.
clang --target=armv7a-linux-gnueabi -mthumb -march=armv7-a -mfloat-abi=soft \
    -Oz -fPIC -ffreestanding -fno-builtin -fno-stack-protector -fvisibility=hidden \
    -fno-unwind-tables -fno-asynchronous-unwind-tables -fno-jump-tables \
    -ffunction-sections -fdata-sections -c fel_single.c -o build/fel_single_trial.o
clang --target=armv7a-linux-gnueabi -march=armv7-a -mthumb -mfloat-abi=soft \
    -fuse-ld=lld -nostdlib -static -Wl,--no-undefined,--gc-sections,--build-id=none \
    -Wl,-T,build/trial-entry.ld build/fel_single_trial.o -o build/fel_single.elf
python3 verify_fel_flat.py build/fel_single.elf qn91b_fel_single.bin
cc -O2 -Wall -Wextra -Werror -fno-pie -no-pie test_fel_single.c fel_rebuild.c -o build/test_fel_single
build/test_fel_single
if command -v arm-linux-gnueabihf-gcc >/dev/null && command -v qemu-arm >/dev/null; then
    arm-linux-gnueabihf-gcc -static -O2 -Wall -Wextra -Werror -DTEST_FLAT_ARM test_fel_single.c fel_rebuild.c -o build/test_fel_single_arm
    qemu-arm -cpu cortex-a15 build/test_fel_single_arm qn91b_fel_single.bin
elif [[ "${CI:-}" == "true" ]]; then
    echo "Missing required ARM single-buffer execution tools" >&2; exit 1
fi
