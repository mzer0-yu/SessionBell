import json
import os
import runpy
import shutil
import subprocess
import sys
import threading
import wave
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from types import SimpleNamespace
from uuid import uuid4


def render(model, phrase, reference, transcript, ffmpeg, folder):
    import numpy as np

    pcm = folder / "speech.pcm"
    cancelled = folder / "cancel"
    filters = (
        "atempo=1.14,silenceremove=stop_periods=-1:stop_duration=0.080:"
        "stop_threshold=-43dB:stop_silence=0.040:detection=peak:window=0.012,"
        "afade=t=in:d=0.012"
    )
    with subprocess.Popen(
        [ffmpeg, "-nostdin", "-hide_banner", "-loglevel", "error",
         "-probesize", "32", "-analyzeduration", "1",
         "-f", "s16le", "-ar", "24000", "-ac", "1", "-blocksize", "4096", "-i", "pipe:0",
         "-af", filters, "-c:a", "pcm_s16le", "-f", "s16le", "-flush_packets", "1", "pipe:1"],
        stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
        creationflags=subprocess.CREATE_NO_WINDOW,
    ) as encoder:
        writer_failed = []

        def copy_audio():
            try:
                with pcm.open("wb", buffering=0) as output:
                    while chunk := encoder.stdout.read1(8192):
                        output.write(chunk)
            except OSError as error:
                writer_failed.append(error)
                encoder.kill()

        writer = threading.Thread(target=copy_audio)
        writer.start()
        try:
            for chunk in model.generate(phrase, reference, transcript, seed=42, max_frames=525, stream=True):
                if cancelled.exists():
                    return False
                samples = np.rint(np.clip(chunk, -1, 1) * 32767).astype("<i2")
                encoder.stdin.write(samples.tobytes())
                encoder.stdin.flush()
            encoder.stdin.close()
            writer.join(timeout=5)
            if writer.is_alive() or encoder.wait(timeout=5) or writer_failed:
                raise RuntimeError("M5 audio conversion failed")
        finally:
            if encoder.poll() is None:
                encoder.kill()
            writer.join()
        if cancelled.exists():
            return False

    data = pcm.read_bytes()
    if not data or len(data) % 2 or not model.stats["eos"]:
        raise RuntimeError("M5 did not finish the announcement")
    with wave.open(str(folder / "speech.wav"), "wb") as output:
        output.setparams((1, 2, 24000, 0, "NONE", "not compressed"))
        output.writeframes(data)
    return True


def file_fingerprint(source, ort):
    info = source.stat()
    return {
        "size": info.st_size,
        "modified": info.st_mtime_ns,
        "runtime": ort.__version__,
        "cpu": os.environ.get("PROCESSOR_IDENTIFIER", ""),
    }


def depth_cache(root, source, ort):
    cache = root / "cache" / "depth-frame.optimized.onnx"
    try:
        marker = json.loads(cache.with_suffix(".json").read_text(encoding="utf-8"))
        if marker == {"source": file_fingerprint(source, ort), "bytes": cache.stat().st_size}:
            return cache
    except (OSError, ValueError):
        pass


def reference_fingerprint(root, ort):
    return {
        "encoder": file_fingerprint(root / "models/M5-TTS-50M-ONNX/codec_encoder.onnx", ort),
        "audio": file_fingerprint(root / "reference.wav", ort),
        "format": 1,
    }


def read_reference_codes(cache, fingerprint):
    import numpy as np

    try:
        if cache.stat().st_size > 256 * 1024:
            return None
        record = json.loads(cache.read_text(encoding="utf-8"))
        if record.get("source") != fingerprint:
            return None
        codes = np.asarray(record["codes"])
        if (codes.ndim == 2 and codes.shape[1] == 16 and codes.size and codes.dtype.kind in "iu"
                and codes.min() >= 0 and codes.max() <= 2047):
            return codes.astype(np.int64)
    except (OSError, ValueError, TypeError, KeyError, AttributeError):
        pass


def write_reference_codes(cache, fingerprint, codes):
    pending = cache.with_name(f"{cache.stem}-{uuid4().hex}.tmp")
    try:
        cache.parent.mkdir(exist_ok=True)
        pending.write_text(json.dumps({"source": fingerprint, "codes": codes.tolist()}), encoding="utf-8")
        pending.replace(cache)
    except OSError:
        pass
    finally:
        try:
            pending.unlink(missing_ok=True)
        except OSError:
            pass


def set_cpu_threads(options, threads):
    options.intra_op_num_threads = threads
    options.inter_op_num_threads = 1
    options.add_session_config_entry("session.intra_op.allow_spinning", "0")
    options.add_session_config_entry("session.inter_op.allow_spinning", "0")


def prepare_depth_cache(root):
    import infer_onnx
    import onnxruntime as ort

    source = root / "models/M5-TTS-50M-ONNX/depth_frame.onnx"
    folder = root / "cache"
    folder.mkdir(exist_ok=True)
    cache = folder / "depth-frame.optimized.onnx"
    pending = folder / f"depth-frame-{uuid4().hex}.onnx"
    marker = cache.with_suffix(".json")
    next_marker = pending.with_suffix(".json")
    if shutil.disk_usage(folder).free < source.stat().st_size + 256 * 1024**2:
        raise OSError("Insufficient space for the optional M5 depth cache")
    options = ort.SessionOptions()
    set_cpu_threads(options, 4)
    options.execution_mode = ort.ExecutionMode.ORT_SEQUENTIAL
    options.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
    options.optimized_model_filepath = str(pending)
    try:
        before = file_fingerprint(source, ort)
        infer_onnx.create_session(source, options, ["CPUExecutionProvider"], "CPUExecutionProvider")
        if before != file_fingerprint(source, ort):
            raise RuntimeError("The M5 depth model changed while the cache was built")
        next_marker.write_text(json.dumps({"source": before, "bytes": pending.stat().st_size}), encoding="utf-8")
        pending.replace(cache)
        next_marker.replace(marker)
    finally:
        pending.unlink(missing_ok=True)
        next_marker.unlink(missing_ok=True)


def load_model(root, reference_cached=False):
    import infer_onnx
    import onnxruntime as ort

    create_session = infer_onnx.create_session
    factories = {}
    keep_depth = threading.Event()
    optimized = depth_cache(root, root / "models/M5-TTS-50M-ONNX/depth_frame.onnx", ort)

    def capture_session(path, options, providers, requested_provider):
        if optimized is not None and path.name == "depth_frame.onnx":
            cached_options = ort.SessionOptions()
            set_cpu_threads(cached_options, options.intra_op_num_threads)
            cached_options.execution_mode = options.execution_mode
            cached_options.graph_optimization_level = ort.GraphOptimizationLevel.ORT_DISABLE_ALL

            def open_depth():
                try:
                    return create_session(optimized, cached_options, providers, requested_provider)
                except RuntimeError:
                    session = create_session(path, options, providers, requested_provider)
                    keep_depth.set()
                    return session

            factories["depth_frame"] = open_depth
        elif optimized is not None and path.name == "backbone.onnx":
            factories["backbone"] = lambda: create_session(path, options, providers, requested_provider)
        elif path.name == "codec_decoder_cached.onnx":
            decoder_options = ort.SessionOptions()
            set_cpu_threads(decoder_options, options.intra_op_num_threads)
            decoder_options.execution_mode = options.execution_mode
            decoder_options.graph_optimization_level = options.graph_optimization_level
            decoder_options.enable_cpu_mem_arena = False
            factories["codec_decoder"] = lambda: create_session(path, decoder_options, providers, requested_provider)
        elif not (reference_cached and path.name == "codec_encoder.onnx"):
            return create_session(path, options, providers, requested_provider)
        # Model setup records provider metadata. The real session is opened and checked for each request.
        return SimpleNamespace(
            get_providers=lambda: [requested_provider],
            get_provider_options=lambda: {requested_provider: {}},
        )

    infer_onnx.create_session = capture_session
    try:
        model = infer_onnx.M5Onnx(root / "models/M5-TTS-50M-ONNX", threads=4, local_files_only=True)
    finally:
        infer_onnx.create_session = create_session
    for name in factories:
        del model.sessions[name]
    return model, factories, keep_depth


def main():
    os.environ["HF_HUB_OFFLINE"] = "1"
    os.environ["TRANSFORMERS_OFFLINE"] = "1"
    root = Path(__file__).resolve().parent
    sys.path.insert(0, str(root / "M5-TTS"))
    if sys.argv[1:] == ["--prepare-depth-cache"]:
        prepare_depth_cache(root)
        return
    scratch = Path(sys.argv[1]).resolve()
    normalize = runpy.run_path(str(root / "speak.py"))["normalize_for_speech"]
    import onnxruntime as ort
    import text_normalization
    from infer_onnx import read_reference

    text_normalization.normalize_text = lambda text, **kwargs: text
    reference = root / "reference.wav"
    transcript = (root / "reference.txt").read_text(encoding="utf-8").strip()
    cache = root / "cache" / "reference-codes.json"
    fingerprint = reference_fingerprint(root, ort)
    reference_codes = read_reference_codes(cache, fingerprint)
    model, factories, keep_depth = load_model(root, reference_cached=reference_codes is not None)
    if reference_codes is None:
        reference_codes = model.encode_reference(read_reference(reference, model.sample_rate))
        if fingerprint == reference_fingerprint(root, ort):
            write_reference_codes(cache, fingerprint, reference_codes)
    model.encode_reference = lambda audio: reference_codes
    # The fixed reference is already encoded. Generation only needs the cached codes.
    del model.sessions["codec_encoder"]
    ffmpeg = root.parent / "qwen/ffmpeg.exe"
    print("ready", flush=True)
    for line in sys.stdin:
        request = json.loads(line)
        folder = (scratch / request["id"]).resolve()
        if folder.parent != scratch or not folder.name.startswith("m5-") or not folder.is_dir():
            continue
        outcome = "failed"
        try:
            if (folder / "cancel").exists():
                continue
            if len(factories) == 1:
                name, create = next(iter(factories.items()))
                model.sessions[name] = create()
            elif factories:
                with ThreadPoolExecutor(max_workers=len(factories)) as pool:
                    model.sessions.update(zip(factories, pool.map(lambda create: create(), factories.values())))
            if render(model, normalize(request["text"]), reference, transcript, ffmpeg, folder):
                outcome = "done"
        except Exception as error:
            # Some native inference errors do not derive from RuntimeError.
            print(f"M5 streaming request failed ({type(error).__name__}).", file=sys.stderr, flush=True)
        finally:
            if keep_depth.is_set() and "depth_frame" in model.sessions:
                factories.pop("depth_frame", None)
                if "backbone" in model.sessions:
                    factories.pop("backbone", None)
            for name in factories:
                model.sessions.pop(name, None)
            (folder / outcome).touch()
            print(request["id"], flush=True)


if __name__ == "__main__":
    main()
