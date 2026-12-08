"""The NPU execution provider of a TOPST AI-G board for ONNX Runtime (TelechipsNDolphinExecutionProvider): its library,
and what TOPST Toolkit needs to install and check it.

A program uses ONNX Runtime's own functions and names the provider:

    import onnxruntime as ort

    options = ort.SessionOptions()
    options.intra_op_num_threads = 1                       # CPU threads for the part behind the NPU
    options.log_severity_level = 3                         # errors only
    session = ort.InferenceSession("yolov8m_npu.onnx", sess_options=options,
                                   providers=["TelechipsNDolphinExecutionProvider"])
    name = session.get_inputs()[0].name
    outputs = session.run(None, {name: picture})           # picture: uint8 [1, height, width, 3], RGB

The model file is the one TOPST Toolkit writes as "ONNX Runtime용 모델" (7 내보내기). Its first part runs on the NPU;
what the NPU cannot do, behind it, runs on the CPU, so the outputs are those of the original model. Nothing is compiled
on the board: other .onnx files run on the CPU only.

The other NPU cluster: providers=[("TelechipsNDolphinExecutionProvider", {"npu": "1"})]. ONNX Runtime's other ways to
pick a provider work too (SessionOptions.add_provider_for_devices, a selection policy).

How ONNX Runtime knows the provider. ONNX Runtime opens a session with a provider of a separate library only after the
library was registered with it. TOPST Toolkit's install has the app's Python do that for every program: a line in
site-packages/topst-ort.pth calls register_on_import() when Python starts, and the library is registered right after
the program imports onnxruntime (well under a millisecond; the NPU is not opened for it). A program that registers the
library itself as well, under a name of its own (onnxruntime.register_execution_provider_library, as TOPST Toolkit's
examples did before 0.4.0), still works. get_library_path() gives the library's path wherever this package is.

Usage data (telemetry). ONNX Runtime 1.32 and newer collect data about their use, keep it under ~/.cache/Microsoft and
send it to Microsoft, unless the environment variable ORT_DISABLE_TELEMETRY is 1 when ONNX Runtime starts (see
Privacy.md in the onnxruntime package). A board should not do that unasked, so TOPST Toolkit's install sets the
variable to 1 for every program of its Python (a line in site-packages/topst-ort.pth), and importing this package does
the same. Both leave the variable alone when the program has set it itself: ORT_DISABLE_TELEMETRY=0 keeps what ONNX
Runtime does by default. telemetry_off() tells which way ONNX Runtime started.

`python3 -m telechips_ndolphin_ep` says in one line whether ONNX Runtime can use the NPU on this board.
"""
# The app's Python imports this package at every start (topst-ort.pth), so it imports only what Python has loaded by
# then: threading alone took 22 ms of a board's start (measured 2026-12-08), _thread is built in.
import _thread
import os
import sys

__version__ = "0.4.0"
__all__ = ["register", "register_on_import", "registered_on_import", "get_library_path", "get_ep_name", "get_ep_names",
           "telemetry_off"]

EP_NAME = "TelechipsNDolphinExecutionProvider"
LIBRARY_NAME = "libtelechips_ndolphin_ep.so"
REGISTRATION_NAME = "telechips_ndolphin_ep"
TELEMETRY_SWITCH = "ORT_DISABLE_TELEMETRY"

_lock = _thread.allocate_lock()
_registered = False
_on_import = False          # registered as the program imported onnxruntime (register_on_import)


def _keep_usage_data_here():
    """Turns ONNX Runtime's telemetry off for this process, unless the program has decided about it itself.

    Returns whether ONNX Runtime starts (or started) with its telemetry off.
    """
    asked = os.environ.get(TELEMETRY_SWITCH)
    if asked is not None:
        return asked == "1"
    os.environ[TELEMETRY_SWITCH] = "1"      # for ONNX Runtime when it starts, and for the programs this one starts
    started = sys.modules.get("onnxruntime")
    if started is None:
        return True
    # onnxruntime was imported first: it read the variable then, and has begun. Its own switch stops what it still can.
    try:
        started.disable_telemetry_events()
    except Exception:
        pass
    import warnings
    warnings.warn("onnxruntime was imported before telechips_ndolphin_ep, so ONNX Runtime started with its telemetry "
                  "on (usage data for Microsoft). Import telechips_ndolphin_ep first, or set ORT_DISABLE_TELEMETRY=1.",
                  RuntimeWarning, stacklevel=3)
    return False


_telemetry_off = _keep_usage_data_here()


def telemetry_off():
    """Whether ONNX Runtime in this process starts (or started) with its telemetry off: no usage data for Microsoft."""
    return _telemetry_off


def get_library_path():
    """The execution provider library, for onnxruntime.register_execution_provider_library."""
    return os.path.join(os.path.dirname(os.path.abspath(__file__)), LIBRARY_NAME)


def get_ep_name():
    """The name of the execution provider."""
    return EP_NAME


def get_ep_names():
    """The names of the execution providers in the library: the one."""
    return [EP_NAME]


def _devices(ort):
    return [device for device in ort.get_ep_devices() if device.ep_name == EP_NAME]


def register(ort=None):
    """Makes the execution provider known to ONNX Runtime, once per process. Returns its devices: the NPU.

    TOPST Toolkit's install has it done when a program imports onnxruntime (register_on_import); the install check
    calls it itself. `ort` is the onnxruntime module (imported here when not given).
    """
    global _registered
    if ort is None:
        import onnxruntime as ort
    if not hasattr(ort, "register_execution_provider_library") or not hasattr(ort, "get_ep_devices"):
        raise RuntimeError("telechips_ndolphin_ep needs ONNX Runtime 1.32 or newer; this is ONNX Runtime %s"
                           % getattr(ort, "__version__", "?"))
    with _lock:
        found = _devices(ort)
        if not found:
            library = get_library_path()
            if not os.path.isfile(library):
                raise RuntimeError("the execution provider library is missing: %s" % library)
            try:
                ort.register_execution_provider_library(REGISTRATION_NAME, library)
            except Exception:
                if not _registered:
                    raise
                # registered before in this process and still registered: the library offers no NPU here
            _registered = True
            found = _devices(ort)
    if not found:
        raise RuntimeError("ONNX Runtime found no NPU: this is not a TOPST AI-G board (no /dev/npu0 or /dev/npu1)")
    return found


def register_on_import():
    """Registers the execution provider with onnxruntime as soon as the program imports it, so that a program only
    names the provider. TOPST Toolkit's install calls this from site-packages/topst-ort.pth when Python starts.

    Python finds and runs onnxruntime as always; the registration follows, once. It never raises: where the provider
    cannot be registered, the program goes on as it would without it (`python3 -m telechips_ndolphin_ep` says why).
    """
    try:
        started = sys.modules.get("onnxruntime")
        if started is not None:
            _register_quietly(started)
        elif not any(isinstance(finder, _OnImport) for finder in sys.meta_path):
            sys.meta_path.insert(0, _OnImport())
    except Exception:
        pass


def registered_on_import():
    """Whether the provider was registered as this program imported onnxruntime (register_on_import)."""
    return _on_import


def _register_quietly(ort):
    """register() for register_on_import(): what goes wrong there is for the program's own session to find out."""
    global _on_import
    try:
        register(ort)
        _on_import = True
    except Exception:
        pass


class _OnImport(object):
    """Waits in sys.meta_path for `import onnxruntime`: Python's own finders find the package as always, and right
    after it has run the provider is registered with it. Then this leaves sys.meta_path."""

    def __init__(self):
        self.looking = False

    def find_spec(self, fullname, path=None, target=None):
        if fullname != "onnxruntime" or self.looking:
            return None
        self.looking = True
        try:
            import importlib.util
            spec = importlib.util.find_spec(fullname)       # the other finders: this one says nothing while it looks
        except Exception:
            return None
        finally:
            self.looking = False
        loader = getattr(spec, "loader", None)
        run = getattr(loader, "exec_module", None)
        if run is None:
            return spec
        finder = self

        def exec_module(module):
            try:
                run(module)
            finally:
                finder.leave()
            _register_quietly(module)

        try:
            loader.exec_module = exec_module    # this import's own loader; its other functions stay as they are
        except Exception:
            pass
        return spec

    def leave(self):
        try:
            sys.meta_path.remove(self)
        except ValueError:
            pass
