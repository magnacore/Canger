---
name: slow-disk
description: Find out what Canger does on a slow disk, and prove a freeze is gone, without a slow disk. Use when a report says Canger freezes, hangs or lags on a USB drive, a network share or just after mounting, and after any change to what is read while drawing or handling keys.
---

# Canger on a slow disk

A development machine has a fast disk and a warm cache, so a read on the interface's thread costs
nothing and cannot be noticed. On a 4 TB USB disk just after mounting, the same reads froze
Canger for the better part of a minute.

```bash
python3 tools/latency.py src/Canger.App/bin/Debug/net10.0/canger /usr/local/bin/canger
```

Each program runs on a simulated disk where every first read costs 80 ms. It prints how long each
key took to show, and **every slow read made on the interface's own thread**. That count is the
result: it should be none. A release before the fix gave 709.

## What misled us

1. **Read-only is not the same test.** ext4 scans its free-space maps after every *read-write*
   mount (`ext4lazyinit`), which kept the disk busy for 175 s and made each read 10 to 20 times
   slower. Mounted read-only for safety, the same disk showed no freeze at all, and a wrong cause
   was announced on the strength of it.
2. **Record the real thing.** What settled it was sampling `/proc/<pid>/task/*/{stack,wchan}`,
   `/proc/diskstats` and the kernel's threads once a second while the user reproduced the freeze.
3. **.NET hides from `LD_PRELOAD`.** It finds `statx` with `dlsym` on libc's own handle, so a
   wrapper is never called unless `dlsym` is interposed too. `tools/slowdisk.c` does this. A
   census of a program that reports suspiciously few reads has probably missed them.
4. **A cached read must be free.** The first simulator took its lock for paths already read, so
   they queued behind the disk. That showed 15 s for a listing that takes 3.4 s.
5. **Some keys do nothing.** Timing a key that does not move the cursor measures the timeout.

## Writing code that reads

Nothing reached from `Draw` or from a key may read a disk directly. Go through
`DirectoryCache.Reader` (`BackgroundReader`): the read runs elsewhere and returns a value, and the
interface's thread puts it in place. The tests in `SlowDiskTests` hold a read shut with a gate, so
they test this without timing anything.
