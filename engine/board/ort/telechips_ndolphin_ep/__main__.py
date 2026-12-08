"""python3 -m telechips_ndolphin_ep: one JSON line that says whether ONNX Runtime can use the NPU on this board.

Exit code 0 when it can. No model is loaded and the NPU is not started: the line tells that ONNX Runtime loads the
execution provider library and that the library sees the NPU (TOPST Toolkit runs this after it has put ONNX Runtime
on a board). "telemetry" is "off" when ONNX Runtime started without its collection of usage data for Microsoft;
"auto" is "on" when this Python registered the provider as onnxruntime was imported, so that a program only names it.
"""
import json
import sys


def report():
    import telechips_ndolphin_ep as package
    result = {"ok": False, "package": package.__version__, "provider": package.get_ep_name(),
              "telemetry": "off" if package.telemetry_off() else "on"}
    try:
        import numpy
        result["numpy"] = numpy.__version__
        import onnxruntime as ort
        result["onnxruntime"] = ort.__version__
        result["auto"] = "on" if package.registered_on_import() else "off"
        device = package.register(ort)[0]
        about = dict(device.ep_metadata)
        result["library"] = about.get("version", "")
        result["npu"] = [int(n) for n in about.get("npu_clusters", "").split(",") if n.strip().isdigit()]
        result["vendor"] = device.ep_vendor
        result["ok"] = True
    except Exception as error:      # whatever went wrong is the answer
        result["problem"] = "%s: %s" % (type(error).__name__, error)
    return result


if __name__ == "__main__":
    answer = report()
    print(json.dumps(answer, sort_keys=True))
    sys.exit(0 if answer["ok"] else 1)
