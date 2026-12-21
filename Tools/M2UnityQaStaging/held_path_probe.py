"""Pure synthetic model of the held-path contract. Never calls filesystem APIs."""
import argparse
from contextlib import ExitStack, contextmanager
from dataclasses import dataclass
import json
import re
from typing import ContextManager, Protocol

DATA = b"SailwindCoop path-only test fixture\n"
ROOT_PATH = ("synthetic-disposable",)
FILE_NAME = "probe.txt"


class ExistingPath(ValueError):
    """The exclusive create operation refused an already existing name."""


@dataclass(frozen=True)
class Identity:
    volume: str
    components: tuple[str, ...]
    serial: int
    directory: bool


class HandleBackend(Protocol):
    def hold_test_root(self) -> ContextManager[object]: ...
    def identify(self, handle: object) -> Identity: ...
    def new_directory(self, parent: object, name: str) -> ContextManager[object]: ...
    def new_file(self, parent: object, name: str) -> ContextManager[object]: ...
    def open_file_read(self, parent: object, name: str) -> ContextManager[object]: ...
    def write(self, file_handle: object, payload: bytes) -> None: ...
    def read_at_start(self, file_handle: object) -> bytes: ...


def require_preexisting_refusal(attempt):
    entered = False
    try:
        with attempt():
            entered = True
    except ExistingPath as error:
        if entered:
            raise ValueError("Exclusive create reported an existing path only after entry") from error
        return
    # Report entry outside the context so that exit cannot suppress this failure.
    raise ValueError("Exclusive create unexpectedly accepted a preexisting name")


def require_expected(api, handle, expected):
    if api.identify(handle) != expected:
        raise ValueError("Held identity changed or escaped its exact synthetic path")


def check_child(api, handle, root, name, directory):
    child = api.identify(handle)
    if (child.volume != root.volume or child.components != root.components + (name,) or
            child.serial == root.serial or child.directory != directory):
        raise ValueError("New child escaped the exact held parent identity")
    return child


def run_contract(api: HandleBackend, run_id: str):
    if not re.fullmatch(r"[a-f0-9]{32}", run_id) or int(run_id, 16) == 0:
        raise ValueError("Expected a fresh synthetic 32-hex run id")
    name = "path-only-" + run_id
    with ExitStack() as stack:
        root_handle = stack.enter_context(api.hold_test_root())
        root = api.identify(root_handle)
        if root.components != ROOT_PATH or not root.directory:
            raise ValueError("Expected the fixed synthetic model root")
        require_expected(api, root_handle, root)
        dir_handle = stack.enter_context(api.new_directory(root_handle, name))
        child = check_child(api, dir_handle, root, name, True)
        require_expected(api, root_handle, root)
        require_expected(api, dir_handle, child)
        require_preexisting_refusal(lambda: api.new_directory(root_handle, name))

        require_expected(api, root_handle, root)
        require_expected(api, dir_handle, child)
        with api.new_file(dir_handle, FILE_NAME) as f:
            saved = check_child(api, f, child, FILE_NAME, False)
            require_expected(api, root_handle, root)
            require_expected(api, dir_handle, child)
            require_expected(api, f, saved)
            api.write(f, DATA)
            if api.read_at_start(f) != DATA:
                raise ValueError("Synthetic bytes differ on the write handle")
            require_expected(api, f, saved)
        require_expected(api, root_handle, root)
        require_expected(api, dir_handle, child)
        require_preexisting_refusal(lambda: api.new_file(dir_handle, FILE_NAME))
        with api.open_file_read(dir_handle, FILE_NAME) as f:
            require_expected(api, f, saved)
            if api.read_at_start(f) != DATA:
                raise ValueError("Synthetic preexisting bytes changed")
        require_expected(api, root_handle, root)
        require_expected(api, dir_handle, child)
    return {"mode": "synthetic-memory-model-only", "launchable": False,
            "checkedExactBytes": True, "refusedExistingDirectoryAndFile": True}


@dataclass
class Entry:
    identity: Identity
    contents: bytes = b""


@dataclass(eq=False)
class Handle:
    entry: Entry
    writable: bool = False
    closed: bool = False


class MemoryBackend:
    """Reference fake: neither this module nor the CLI performs filesystem I/O."""

    def __init__(self):
        root = Entry(Identity("memory-volume", ROOT_PATH, 1, True))
        self.objects = {ROOT_PATH: root}
        self.next_serial = 2
        self.actions = []
        self.last_write_handle = None

    @contextmanager
    def hold(self, entry, writable=False):
        handle = Handle(entry, writable)
        try:
            yield handle
        finally:
            handle.closed = True

    def hold_test_root(self):
        return self.hold(self.objects[ROOT_PATH])

    def identify(self, handle):
        if handle.closed:
            raise ValueError("Operation on closed fake handle")
        return handle.entry.identity

    def make_new(self, parent, name, directory):
        identity = self.identify(parent)
        if not identity.directory:
            raise ValueError("Parent handle is not a directory")
        key = identity.components + (name,)
        if key in self.objects:
            self.actions.append(("refused-existing", key))
            raise ExistingPath(name)
        entry = Entry(Identity(identity.volume, key, self.next_serial, directory))
        self.next_serial += 1
        self.objects[key] = entry
        self.actions.append(("new-directory" if directory else "new-file", key))
        return self.hold(entry, writable=not directory)

    def new_directory(self, parent, name):
        return self.make_new(parent, name, True)

    def new_file(self, parent, name):
        return self.make_new(parent, name, False)

    def open_file_read(self, parent, name):
        identity = self.identify(parent)
        target = self.objects[identity.components + (name,)]
        if target.identity.directory:
            raise ValueError("Expected synthetic regular file")
        return self.hold(target)

    def write(self, file_handle, payload):
        identity = self.identify(file_handle)
        if not file_handle.writable or identity.directory:
            raise ValueError("Synthetic write requires the exclusive file handle")
        self.last_write_handle = file_handle
        self.actions.append(("write", identity.components))
        file_handle.entry.contents = bytes(payload)

    def read_at_start(self, file_handle):
        identity = self.identify(file_handle)
        if identity.directory:
            raise ValueError("Synthetic read requires a file")
        token = "read-on-write-handle" if file_handle is self.last_write_handle else "read-on-fresh-handle"
        self.actions.append((token, identity.components))
        return bytes(file_handle.entry.contents)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--model", action="store_true", help="run the in-memory model, with no writes")
    if not parser.parse_args().model:
        parser.error("Only the in-memory --model is available. There is no native write mode.")
    print(json.dumps(run_contract(MemoryBackend(), "a" * 32), indent=2))
