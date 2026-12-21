"""Read-only, elevated-privilege-free Windows path identity for the QA planner."""
import ctypes
from dataclasses import dataclass
import re
import stat
from uuid import UUID

VOLUME_PATH = re.compile(r"\\\\\?\\Volume\{([0-9a-fA-F-]{36})\}\\(.*)")
FILE_READ_ATTRIBUTES = 0x80
SHARE_ALL = 7  # FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE
OPEN_EXISTING = 3
FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000
FILE_FLAG_BACKUP_SEMANTICS = 0x02000000  # required to open directories
FILE_ATTRIBUTE_DIRECTORY = 0x10
FILE_ATTRIBUTE_REPARSE_POINT = 0x400
FILE_STANDARD_INFO_CLASS = 1
FILE_ATTRIBUTE_TAG_INFO_CLASS = 9
FILE_ID_INFO_CLASS = 18
VOLUME_NAME_GUID = 1  # combined with FILE_NAME_NORMALIZED (zero)
KF_FLAG_DONT_VERIFY = 0x4000  # retrieve name only; validate it on a fixed drive next
FOLDERID_LOCAL_APP_DATA_LOW = UUID("a520a1a4-1780-4ff6-bd18-167343c5af16")
DWORD = ctypes.c_uint32
HANDLE = ctypes.c_void_p
INVALID_HANDLE_VALUE = HANDLE(-1).value


class Guid(ctypes.Structure):
    _fields_ = (("d1", DWORD), ("d2", ctypes.c_uint16), ("d3", ctypes.c_uint16),
                ("d4", ctypes.c_ubyte * 8))


class FileId(ctypes.Structure):
    _fields_ = (("volume_serial", ctypes.c_uint64), ("file_id", ctypes.c_ubyte * 16))


class AttributeTag(ctypes.Structure):
    _fields_ = (("attributes", DWORD), ("tag", DWORD))


class StandardInfo(ctypes.Structure):
    _fields_ = (("allocation_size", ctypes.c_int64), ("end_of_file", ctypes.c_int64),
                ("number_of_links", DWORD), ("delete_pending", ctypes.c_ubyte),
                ("directory", ctypes.c_ubyte))


def require_single_named_leaf(standard, path):
    if standard.directory or standard.delete_pending or standard.number_of_links != 1:
        raise ValueError(f"Unknown, multiple or unstable links on input file: {path}")


@dataclass(frozen=True)
class PhysicalPath:
    volume: UUID
    parts: tuple
    anchor_id: tuple
    absent: tuple = ()


def parse_final_path(value):
    match = VOLUME_PATH.fullmatch(value)
    if not match:
        raise ValueError(f"No normalized local volume-GUID path: {value!r}")
    volume, suffix = match.groups()
    parts = tuple(suffix.split("\\")) if suffix else ()
    if any(not p or p in (".", "..") or ":" in p or "/" in p or p[-1] in ". " for p in parts):
        raise ValueError(f"Unsupported canonical path component: {value!r}")
    return UUID(volume), tuple(part.casefold() for part in parts)


def clean_absent_tail(parts):
    parts = tuple(parts)
    for part in parts:
        # Only the decimal/ASCII fixture namespace, never device names or short aliases.
        if (not re.fullmatch(r"[a-zA-Z0-9_. -]+", part) or part in (".", "..") or
                part[-1] in ". " or part.split(".", 1)[0].upper() in
                {"CON", "PRN", "AUX", "NUL", *(f"COM{i}" for i in range(10)),
                 *(f"LPT{i}" for i in range(10))}):
            raise ValueError(f"Unsupported absent path component: {part!r}")
    return tuple(part.casefold() for part in parts)


def below(path, root):
    return (path.volume == root.volume and len(path.parts) > len(root.parts) and
            path.parts[:len(root.parts)] == root.parts)


def same_location(left, right):
    if left.absent or right.absent:
        return left.volume == right.volume and left.parts == right.parts
    return (left.volume == right.volume and
            (left.parts == right.parts or left.anchor_id == right.anchor_id))


def physical_overlap(left, right):
    return same_location(left, right) or below(left, right) or below(right, left)


def local_low_path():
    shell = ctypes.WinDLL("shell32", use_last_error=True)
    ole = ctypes.WinDLL("ole32", use_last_error=True)
    get = shell.SHGetKnownFolderPath
    get.argtypes = (ctypes.POINTER(Guid), DWORD, HANDLE, ctypes.POINTER(ctypes.c_void_p))
    get.restype = ctypes.c_int32  # HRESULT
    free = ole.CoTaskMemFree
    free.argtypes = (ctypes.c_void_p,)
    free.restype = None
    ptr = ctypes.c_void_p()
    folder = Guid.from_buffer_copy(FOLDERID_LOCAL_APP_DATA_LOW.bytes_le)
    try:
        if get(ctypes.byref(folder), KF_FLAG_DONT_VERIFY, None, ctypes.byref(ptr)) != 0 or not ptr.value:
            raise ValueError("Windows did not report the LocalLow Known Folder")
        return ctypes.wstring_at(ptr.value)
    finally:
        if ptr.value:
            free(ptr)


def observe_handle(handle, path, directory):
    km = ctypes.WinDLL("kernel32", use_last_error=True)
    get_final = km.GetFinalPathNameByHandleW
    get_final.argtypes = (HANDLE, ctypes.c_wchar_p, DWORD, DWORD)
    get_final.restype = DWORD
    query = km.GetFileInformationByHandleEx
    query.argtypes = (HANDLE, ctypes.c_int, ctypes.c_void_p, DWORD)
    query.restype = ctypes.c_int

    attrs = AttributeTag()
    if not query(handle, FILE_ATTRIBUTE_TAG_INFO_CLASS, ctypes.byref(attrs), ctypes.sizeof(attrs)):
        raise ctypes.WinError(ctypes.get_last_error())
    if attrs.attributes & FILE_ATTRIBUTE_REPARSE_POINT or bool(attrs.attributes & FILE_ATTRIBUTE_DIRECTORY) != directory:
        raise ValueError(f"Unexpected handle attributes: {path}")
    if not directory:
        standard = StandardInfo()
        if not query(handle, FILE_STANDARD_INFO_CLASS, ctypes.byref(standard), ctypes.sizeof(standard)):
            raise ctypes.WinError(ctypes.get_last_error())
        require_single_named_leaf(standard, path)
    file_id = FileId()
    if not query(handle, FILE_ID_INFO_CLASS, ctypes.byref(file_id), ctypes.sizeof(file_id)):
        raise ctypes.WinError(ctypes.get_last_error())
    if not any(file_id.file_id):
        raise ValueError(f"Windows did not supply a file ID: {path}")
    capacity = 32768
    buffer = ctypes.create_unicode_buffer(capacity)
    chars = get_final(handle, buffer, capacity, VOLUME_NAME_GUID)
    if chars == 0:
        raise ctypes.WinError(ctypes.get_last_error())
    if chars >= capacity:
        raise ValueError(f"Resolved path is too long: {path}")
    volume, parts = parse_final_path(buffer.value)
    return PhysicalPath(volume, parts, (file_id.volume_serial, bytes(file_id.file_id)))


def observe_open_file(stream, path):
    from msvcrt import get_osfhandle

    return observe_handle(get_osfhandle(stream.fileno()), path, False)


def get_existing(path, directory, check_nodes):
    # Caller already restricted the drive and checked the presented path components.
    # An open of the terminal alias itself is rejected based on handle attributes.
    km = ctypes.WinDLL("kernel32", use_last_error=True)
    create = km.CreateFileW
    create.argtypes = (ctypes.c_wchar_p, DWORD, DWORD, ctypes.c_void_p, DWORD, DWORD, HANDLE)
    create.restype = HANDLE
    close = km.CloseHandle
    close.argtypes = (HANDLE,)
    close.restype = ctypes.c_int
    check_nodes(path, directory)
    flags = FILE_FLAG_OPEN_REPARSE_POINT | (FILE_FLAG_BACKUP_SEMANTICS if directory else 0)
    handle = create(str(path), FILE_READ_ATTRIBUTES, SHARE_ALL, None, OPEN_EXISTING, flags, None)
    if handle in (None, INVALID_HANDLE_VALUE):
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        observation = observe_handle(handle, path, directory)
        check_nodes(path, directory)
        return observation
    finally:
        close(handle)


def projected_path(path, check_nodes, resolve=get_existing):
    # A missing leaf never gets opened or created. Resolve its nearest existing
    # non-reparse ancestor and append only safe absent path segments.
    check_nodes(path, True, allow_absent=True)
    tail = []
    ancestor = path
    while True:
        try:
            entry = ancestor.lstat()
        except FileNotFoundError:
            if ancestor == ancestor.parent:
                raise ValueError(f"No existing ancestor: {path}")
            tail.append(ancestor.name)
            ancestor = ancestor.parent
            continue
        if entry.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT or not stat.S_ISDIR(entry.st_mode):
            raise ValueError(f"Unsafe ancestor: {ancestor}")
        break
    if not tail:
        raise ValueError(f"Expected a fresh absent path: {path}")
    absent = clean_absent_tail(reversed(tail))
    final = resolve(ancestor, True, check_nodes)
    check_nodes(path, True, allow_absent=True)
    return PhysicalPath(final.volume, final.parts + absent, final.anchor_id, absent)
