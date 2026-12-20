"""Read Darwin process identity and argv. Kernel creation times are in microseconds."""

import ctypes
import errno
import os
import subprocess
import sys
from functools import lru_cache


class _BsdInfo(ctypes.Structure):
    _fields_ = [
        ("flags", ctypes.c_uint32), ("status", ctypes.c_uint32), ("xstatus", ctypes.c_uint32),
        ("pid", ctypes.c_uint32), ("ppid", ctypes.c_uint32), ("uid", ctypes.c_uint32),
        ("gid", ctypes.c_uint32), ("ruid", ctypes.c_uint32), ("rgid", ctypes.c_uint32),
        ("svuid", ctypes.c_uint32), ("svgid", ctypes.c_uint32), ("reserved", ctypes.c_uint32),
        ("comm", ctypes.c_char * 16), ("name", ctypes.c_char * 32),
        ("nfiles", ctypes.c_uint32), ("pgid", ctypes.c_uint32), ("pjobc", ctypes.c_uint32),
        ("dev", ctypes.c_uint32), ("tpgid", ctypes.c_uint32), ("nice", ctypes.c_int32),
        ("start_sec", ctypes.c_uint64), ("start_usec", ctypes.c_uint64),
    ]


@lru_cache(maxsize=1)
def _system():
    lib = ctypes.CDLL("/usr/lib/libSystem.B.dylib", use_errno=True)
    lib.proc_pidinfo.argtypes = [ctypes.c_int, ctypes.c_int, ctypes.c_uint64, ctypes.c_void_p, ctypes.c_int]
    lib.proc_pidpath.argtypes = [ctypes.c_int, ctypes.c_void_p, ctypes.c_uint32]
    lib.sysctl.argtypes = [ctypes.POINTER(ctypes.c_int), ctypes.c_uint, ctypes.c_void_p,
                           ctypes.POINTER(ctypes.c_size_t), ctypes.c_void_p, ctypes.c_size_t]
    return lib


def _error(operation):
    return OSError(ctypes.get_errno() or errno.EIO, operation)


def creation_time(pid):
    info = _BsdInfo()
    ctypes.set_errno(0)
    count = _system().proc_pidinfo(pid, 3, 0, ctypes.byref(info), ctypes.sizeof(info))  # PROC_PIDTBSDINFO
    if count != ctypes.sizeof(info) or info.pid != pid or not info.start_sec or info.start_usec >= 1_000_000:
        raise _error("proc_pidinfo: no complete matching process identity")
    return (info.start_sec + 11644473600) * 10_000_000 + info.start_usec * 10


def _arguments(pid):
    mib = (ctypes.c_int * 3)(1, 49, pid)  # CTL_KERN, KERN_PROCARGS2
    capacity = os.sysconf("SC_ARG_MAX")
    buffer = ctypes.create_string_buffer(capacity)
    length = ctypes.c_size_t(capacity)
    if _system().sysctl(mib, 3, buffer, ctypes.byref(length), None, 0) != 0:
        raise _error("sysctl: process arguments unavailable")
    raw = buffer.raw[:length.value]
    argc = int.from_bytes(raw[:4], sys.byteorder, signed=True)
    executable_end = raw.find(b"\0", 4)
    if not 0 < argc <= len(raw) or executable_end < 4:
        raise ValueError("Incomplete process arguments")
    offset = executable_end
    while offset < len(raw) and raw[offset] == 0:
        offset += 1
    args = []
    for _ in range(argc):
        end = raw.find(b"\0", offset)
        if end < 0:
            raise ValueError("Incomplete process arguments")
        args.append(os.fsdecode(raw[offset:end]))
        offset = end + 1
    return args


def process_row(pid):
    before = creation_time(pid)
    executable = ctypes.create_string_buffer(4096)  # PROC_PIDPATHINFO_MAXSIZE
    if _system().proc_pidpath(pid, executable, len(executable)) <= 0:
        raise _error("proc_pidpath: executable unavailable")
    args = _arguments(pid)
    if creation_time(pid) != before:
        raise OSError(errno.EAGAIN, "Process identity changed during observation")
    return {"ProcessId": pid, "ExecutablePath": os.fsdecode(executable.value),
            "Arguments": args, "ProcessCreatedAt": before}


def unity_rows():
    # pgrep uses Darwin's native process table and can distinguish an empty candidate set.
    found = subprocess.run(["/usr/bin/pgrep", "-x", "Unity"], capture_output=True, timeout=5, check=False)
    if found.returncode == 1:
        return []
    if found.returncode != 0:
        raise OSError(errno.EIO, "Unity process enumeration failed")
    return [process_row(int(pid)) for pid in found.stdout.splitlines()]
