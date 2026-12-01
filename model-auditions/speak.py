import os
import re
import runpy
import subprocess
import sys
import tempfile
from datetime import date
from pathlib import Path


DIGITS = "零一二三四五六七八九"
UNITS = {
    "mm": "毫米", "cm": "厘米", "m": "米", "km": "千米", "μm": "微米", "um": "微米",
    "ns": "纳秒", "μs": "微秒", "us": "微秒", "ms": "毫秒", "s": "秒", "h": "小时",
    "Hz": "赫兹", "kHz": "千赫兹", "MHz": "兆赫兹",
    "GHz": "吉赫兹", "kg": "千克", "g": "克", "mg": "毫克",
    "W": "瓦", "kW": "千瓦", "kWh": "千瓦时", "V": "伏", "mV": "毫伏",
    "A": "安培", "mA": "毫安", "mAh": "毫安时", "Ω": "欧姆", "kΩ": "千欧姆",
    "Pa": "帕", "kPa": "千帕", "MPa": "兆帕", "GPa": "吉帕",
    "N": "牛顿", "kN": "千牛顿", "N·m": "牛顿米",
    "mm²": "平方毫米", "cm²": "平方厘米", "m²": "平方米",
    "mm³": "立方毫米", "cm³": "立方厘米", "m³": "立方米",
    "°C": "摄氏度", "°F": "华氏度", "KB": "K B", "MB": "M B", "GB": "G B", "TB": "T B",
    "mm/s": "毫米每秒", "m/s": "米每秒", "MB/s": "M B 每秒", "GB/s": "G B 每秒",
    "dB": "分贝", "fps": "帧每秒", "rpm": "转每分钟",
}
FULLWIDTH = str.maketrans({**{chr(code + 0xFEE0): chr(code) for code in range(0x21, 0x7F)
                             if chr(code).isalnum() or chr(code) in ".%+-:#/<=>"},
                             "−": "-", "℃": "°C", "℉": "°F", "µ": "μ"})
NUMBER_SIGNS = {"+": "正", "-": "负", "±": "正负"}
NUMBER = r"[+±-]?(?:(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d+)?|\.\d+)"
CPU_USAGE_PERCENT = re.compile(
    rf"(?<![A-Za-z0-9_])((?i:CPU)[ \t]*占用)(?=\s*"
    rf"(?:(?:下?降|降低|上?升|提高|回落|回升)(?:到|至)|是|为|约为|达到|保持在|低于|高于|超过|从|由)?\s*"
    rf"(?:{NUMBER}\s*%|百分之[零〇一二两三四五六七八九十百千\d]))"
)
GROUPED_NUMBER = re.compile(r"(?<![\d.,，])\d{1,3}(?:[，,]\d{3})+(?!\d|[，,]\d)")
UNIT_PATTERN = "|".join(map(re.escape, sorted(UNITS, key=len, reverse=True)))
MEASUREMENT_PATTERN = rf"({NUMBER})\s*({UNIT_PATTERN})"
SCIENTIFIC_PATTERN = rf"(?<![A-Za-z0-9.])({NUMBER})[eE]([+-]?\d{{1,3}})(?:\s*({UNIT_PATTERN}))?(?![A-Za-z0-9%]|\.\d)"
PORT_PATTERN = r"(?<![A-Za-z0-9])((?i:port)|端口)\s*[:：]?\s*(\d{1,5})(?![A-Za-z0-9]|\.\d)"
MONEY_UNITS = {
    "CNY": ("元", "分"), "RMB": ("元", "分"), "USD": ("美元", "美分"),
    "EUR": ("欧元", "欧分"), "GBP": ("英镑", "便士"), "JPY": ("日元", ""),
}
CURRENCY = r"(?i:" + "|".join(MONEY_UNITS) + r")"
MONEY_PATTERN = rf"(?<![A-Za-z0-9.]){CURRENCY}\s*{NUMBER}(?![A-Za-z0-9%]|[.,]\d)"
FRACTION_PATTERN = r"(?<![A-Za-z0-9./\\-])\d{1,4}\s*/\s*\d{1,4}(?![A-Za-z0-9./\\-])"
FRACTION_CONTEXT = re.compile(r"(?:完成|通过|剩余|占|比例|有|约|达到)\s*$")
COMPARISONS = {">=": "大于等于", "<=": "小于等于", "≥": "大于等于", "≤": "小于等于",
               "≈": "约等于", "≠": "不等于", ">": "大于", "<": "小于"}
COMPARISON_PATTERN = re.compile(r"(?:>=|<=|[≥≤≈≠><])(?=\s*[+±-]?(?:\d|\.\d))")
RANGE_UNIT = rf"(?:%|{UNIT_PATTERN})"
RANGE_PATTERN = re.compile(
    rf"(?<![A-Za-z0-9.])({NUMBER})(?:\s*({RANGE_UNIT}))?\s*[-~–—～至到]\s*"
    rf"({NUMBER})(?:\s*({RANGE_UNIT}))?(?![A-Za-z0-9%]|\.\d)"
)
HAN_BOUNDARY_SPACE = re.compile(
    r"(?<=[\u3400-\u9fff]) *(?=[A-Za-z])|(?<=[A-Za-z]) *(?=[\u3400-\u9fff])"
)
HAN_WORD_SPACE = re.compile(r"(?<=[\u3400-\u9fff]) +(?=[\u3400-\u9fff])")
HAN = re.compile(r"[\u3400-\u9fff]")
LATIN = re.compile(r"[A-Za-z]")
WORD_ACRONYMS = {"CUDA", "JSON", "NASA", "NATO", "RAM"}
TECH_TERMS = {
    "c++": "C plus plus",
    "c#": "C sharp",
    ".net": "dot net",
    "node.js": "Node JS",
    "asp.net": "A S P dot net",
    "ci/cd": "CI CD",
    "b2b": "B to B",
    "o2o": "O to O",
    "p2p": "P to P",
    "github": "Git Hub",
    "gitlab": "Git Lab",
    "openai": "Open AI",
    "powershell": "Power Shell",
    "javascript": "Java Script",
    "typescript": "Type Script",
    "postgresql": "Postgres SQL",
    "sqlite": "SQL lite",
    "vscode": "VS Code",
    "macos": "Mac OS",
    "ios": "i O S",
    "grpc": "G R P C",
    "oauth": "O auth",
    "websocket": "Web Socket",
    "ipv4": "IP 四",
    "ipv6": "IP 六",
}
TECH_TERM_PATTERN = re.compile(
    r"(?<![A-Za-z0-9])(?:" + "|".join(map(re.escape, sorted(TECH_TERMS, key=len, reverse=True)))
    + r")(?![A-Za-z0-9+#])",
    re.IGNORECASE,
)
MIXED_TOKEN = re.compile(
    rf"(?P<date>(?<![A-Za-z0-9])\d{{4}}[-/]\d{{1,2}}[-/]\d{{1,2}}(?![\d/-]))"
    rf"|(?P<year>(?<![A-Za-z0-9.])(?:19|20)\d{{2}}(?=\s*年))"
    rf"|(?P<time>(?<!\d)(?:[01]?\d|2[0-3]):[0-5]\d(?::[0-5]\d)?(?![\d:]))"
    rf"|(?P<http_status>(?<![A-Za-z0-9])(?i:HTTP)\s+[1-5]\d{{2}}(?![A-Za-z0-9]|\.\d))"
    rf"|(?P<port>{PORT_PATTERN})"
    rf"|(?P<scientific>{SCIENTIFIC_PATTERN})"
    rf"|(?P<money>{MONEY_PATTERN})"
    rf"|(?P<version>(?<![A-Za-z0-9])[vV]\d+(?:\.\d+)*(?![A-Za-z0-9]|\.\d)|"
    rf"(?<![A-Za-z0-9.])\d+(?:\.\d+){{2,}}(?![A-Za-z0-9]|\.\d))"
    rf"|(?P<range>{RANGE_PATTERN.pattern})"
    rf"|(?P<percent>{NUMBER}\s*%)"
    rf"|(?P<measure>{MEASUREMENT_PATTERN}(?![A-Za-z0-9]))"
    rf"|(?P<dimension>[234][dD](?![A-Za-z0-9]))"
    rf"|(?P<fraction>{FRACTION_PATTERN})"
    rf"|(?P<code>[A-Za-z]+-?\d+(?:[A-Za-z]+\d*|\d)*(?![A-Za-z0-9.]))"
    rf"|(?P<number>(?<![A-Za-z0-9.]){NUMBER})"
    rf"|(?P<english>[A-Za-z]+)"
)


def digits(text: str) -> str:
    return "".join(DIGITS[int(character)] for character in text)


def cardinal(value: int, leading: bool = True) -> str:
    for magnitude, unit in ((10000, "万"), (1000, "千"), (100, "百"), (10, "十")):
        if value >= magnitude:
            head, tail = divmod(value, magnitude)
            prefix = "" if magnitude == 10 and head == 1 and leading else cardinal(head, leading)
            bridge = "零" if 0 < tail < magnitude // 10 else ""
            return prefix + unit + bridge + (cardinal(tail, False) if tail else "")
    return DIGITS[value]


def spoken_number(text: str) -> str:
    text = text.replace(",", "")
    sign = NUMBER_SIGNS.get(text[0], "")
    integer, separator, fraction = text.lstrip("+±-").partition(".")
    integer = integer or "0"
    if len(integer) >= 8 or (len(integer) > 1 and integer.startswith("0")):
        whole = digits(integer)
    else:
        whole = cardinal(int(integer))
    return sign + whole + ("点" + digits(fraction) if separator else "")


def spoken_quantity(quantity: str, unit: str | None) -> str:
    if unit == "%":
        sign = NUMBER_SIGNS.get(quantity[0], "")
        return sign + "百分之" + spoken_number(quantity.lstrip("+±-"))
    if unit is None:
        return spoken_number(quantity)
    return attach_unit(spoken_number(quantity), unit)


def spoken_money(code: str, amount: str) -> str:
    major, minor = MONEY_UNITS[code]
    sign = NUMBER_SIGNS.get(amount[0], "")
    whole, point, fraction = amount.lstrip("+±-").partition(".")
    if point and (len(fraction) > 2 or not minor):
        return spoken_number(amount) + major
    cents = int(fraction.ljust(2, "0")) if fraction else 0
    integer = spoken_number(whole or "0")
    result = sign + (integer + major if integer != "零" or not cents else "")
    if not cents:
        return result
    if code in {"CNY", "RMB"}:
        jiao, fen = divmod(cents, 10)
        return result + (DIGITS[jiao] + "角" if jiao else "零" if integer != "零" else "") + (
            DIGITS[fen] + "分" if fen else ""
        )
    return result + cardinal(cents) + minor


def attach_unit(spoken: str, unit: str) -> str:
    name, per, denominator = UNITS[unit].partition("每")
    name = name.rstrip()
    gap = " " if name[0].isascii() else ""
    return per + denominator + spoken + gap + name + gap


def spoken_range(token: str) -> str:
    start, start_unit, end, end_unit = RANGE_PATTERN.fullmatch(token).groups()
    if start_unit is None or end_unit is None or start_unit == end_unit:
        shared_unit = start_unit or end_unit
        if shared_unit and shared_unit != "%":
            return attach_unit(spoken_number(start) + "到" + spoken_number(end), shared_unit)
        return spoken_quantity(start, shared_unit) + "到" + spoken_quantity(end, shared_unit)
    return spoken_quantity(start, start_unit) + "到" + spoken_quantity(end, end_unit)


PUNCTUATION = str.maketrans(",;:!?.", "，；：！？。")
CLAUSE_PUNCTUATION = re.compile(r"\s*((?:[,;!?，；：！？]|:(?!//))+|\.{2,}|…+|\.(?![A-Za-z0-9.]))\s*")
DOTTED_ABBREVIATION = re.compile(r"\b(?:[A-Za-z]\.){2,}$")
OPENING_MARKS = "（([【「『“‘\" "
CLOSING_MARKS = "）)]】」』”’\" "


def spoken_english(text: str) -> str:
    if len(text) > 1 and text.isupper() and text not in WORD_ACRONYMS:
        return " ".join(text)
    return re.sub(r"(?<=[a-z])([A-Z]{2,})$", lambda match: " " + " ".join(match[1]), text)


def normalize_mixed_punctuation(text: str) -> str:
    def replace(mark: re.Match[str]) -> str:
        before = text[:mark.start()].rstrip(CLOSING_MARKS)
        after = text[mark.end():].lstrip(OPENING_MARKS)
        if not (HAN.fullmatch(before[-1:]) or HAN.fullmatch(after[:1])):
            return mark[0]
        if mark[1] == "." and DOTTED_ABBREVIATION.search(text[:mark.end(1)]):
            return mark[0]
        if mark[1].startswith(("..", "…")):
            return "，" if after else "。"
        marks = mark[1].translate(PUNCTUATION)
        for strong_mark in "？！。":
            if strong_mark in marks:
                return strong_mark
        return marks[0]

    return CLAUSE_PUNCTUATION.sub(replace, text)


def normalize_for_speech(text: str, *, separate_languages: bool = False) -> str:
    def replace(match: re.Match[str]) -> str:
        token, kind = match[0], match.lastgroup
        if kind == "date":
            year, month, day = re.split(r"[-/]", token)
            try:
                date(int(year), int(month), int(day))
            except ValueError:
                return token
            return digits(year) + "年" + cardinal(int(month)) + "月" + cardinal(int(day)) + "日"
        if kind == "year":
            return digits(token)
        if kind == "time":
            hour, minute, *seconds = token.split(":")
            start = cardinal(int(hour)) + "点"
            if minute == "00" and (not seconds or seconds[0] == "00"):
                return start + "整"
            finish = spoken_number(seconds[0]) + "秒" if seconds and seconds[0] != "00" else ""
            return start + ("零" if minute == "00" else spoken_number(minute)) + "分" + finish
        if kind == "http_status":
            return " H T T P " + digits(token.split()[-1])
        if kind == "port":
            name, number = re.fullmatch(PORT_PATTERN, token).groups()
            spoken = digits(number) if int(number) <= 65535 else spoken_number(number)
            return name + (" " if name.isascii() else "") + spoken
        if kind == "scientific":
            mantissa, exponent, unit = re.fullmatch(SCIENTIFIC_PATTERN, token).groups()
            spoken = spoken_number(mantissa) + "乘以十的" + spoken_number(str(int(exponent))) + "次方"
            return attach_unit(spoken, unit) if unit else spoken
        if kind == "money":
            return spoken_money(token[:3].upper(), token[3:].strip())
        if kind == "version":
            prefix = " V " if token[0] in "vV" else ""
            return prefix + "点".join(map(digits, token.lstrip("vV").split(".")))
        if kind == "range":
            return spoken_range(token)
        if kind == "percent":
            return spoken_quantity(token.removesuffix("%").rstrip(), "%")
        if kind == "measure":
            quantity, unit = re.fullmatch(MEASUREMENT_PATTERN, token).groups()
            return spoken_quantity(quantity, unit)
        if kind == "dimension":
            return digits(token[0]) + "D"
        if kind == "fraction":
            left, right = map(int, token.split("/"))
            if right == 0 or not (
                FRACTION_CONTEXT.search(text[:match.start()]) or text[match.end():].lstrip().startswith("的")
            ):
                return token
            return cardinal(right) + "分之" + cardinal(left)
        if kind == "code":
            return " " + " ".join(digits(part) if part.isdecimal() else spoken_english(part)
                                  for part in re.findall(r"[A-Za-z]+|\d+", token)) + " "
        if kind == "english":
            spoken = spoken_english(token)
            return f" {spoken} " if spoken != token else token
        return spoken_number(token)

    text = text.translate(FULLWIDTH)
    text = GROUPED_NUMBER.sub(lambda match: match[0].replace("，", ","), text)
    text = CPU_USAGE_PERCENT.sub(r"\1率", text)
    if HAN.search(text):
        text = COMPARISON_PATTERN.sub(lambda match: COMPARISONS[match[0]], text)
        if LATIN.search(text):
            text = TECH_TERM_PATTERN.sub(lambda match: " " + TECH_TERMS[match[0].lower()] + " ", text)
    spoken = re.sub(r"\s+", " ", MIXED_TOKEN.sub(replace, text)).strip()
    spoken = HAN_WORD_SPACE.sub("", spoken)
    if separate_languages:
        spoken = HAN_BOUNDARY_SPACE.sub(" ", spoken)
    spoken = normalize_mixed_punctuation(spoken)
    spoken = re.sub(r" +([。！？、，；：,.!?])", r"\1", spoken)
    return re.sub(r"([。！？、，；：]) +", r"\1", spoken)


def synthesize_m5(root: Path, text: str, output: Path) -> None:
    import numpy as np
    import soundfile as sf

    sys.path.insert(0, str(root / "M5-TTS"))
    import text_normalization
    from infer_onnx import M5Onnx

    # The local formatter has already prepared mixed text for the engine.
    text_normalization.normalize_text = lambda text, **kwargs: text
    engine = M5Onnx(root / "models/M5-TTS-50M-ONNX", threads=4, local_files_only=True)
    reference = root / "reference.wav"
    transcript = (root / "reference.txt").read_text(encoding="utf-8").strip()
    frames = list(engine.generate(text, reference, transcript, seed=42, max_frames=525))
    if not frames:
        raise RuntimeError("M5-TTS returned no audio.")
    sf.write(output, np.concatenate(frames), engine.sample_rate)


def prepare_mixed_speech(text: str) -> str:
    return normalize_for_speech(text, separate_languages=True)


def synthesize_firered(root: Path, text: str, output: Path) -> None:
    engine = root / "audio-cpp/audiocpp_cli.exe"
    weights = root / "models/FireRedTTS3-Instruct-GGUF/fireredtts3-instruct-q8_0.gguf"
    reference = root / "reference.wav"
    transcript = (root / "reference.txt").read_text(encoding="utf-8").strip()
    subprocess.run(
        [engine, "--task", "tts", "--family", "fireredtts3", "--model", weights,
         "--backend", "vulkan", "--language", "Chinese", "--text", prepare_mixed_speech(text),
         "--voice-ref", reference, "--reference-text", transcript,
         "--request-option", "template_name=instruct_tts",
         "--request-option", "text_chunk_size=155", "--request-option", "seed=42", "--out", output],
        cwd=engine.parent, stdout=subprocess.DEVNULL, check=True, timeout=100,
    )


def load_cosyvoice3(model_dir: Path, directml_runtime: Path | None = None):
    if directml_runtime is not None:
        sys.path.insert(0, str(directml_runtime))
    import onnxruntime as ort

    if directml_runtime is not None and "DmlExecutionProvider" not in ort.get_available_providers():
        raise RuntimeError("CosyVoice3 requires the isolated DirectML runtime.")

    pipeline = runpy.run_path(str(model_dir / "pipeline.py"))
    voice = pipeline["CosyVoice3"](model_dir, threads=3)
    if directml_runtime is None:
        return voice

    for name in ("flow_estimator", "hift"):
        options = ort.SessionOptions()
        options.enable_mem_pattern = False
        options.intra_op_num_threads = 3
        session = ort.InferenceSession(
            str(model_dir / f"{name}.onnx"),
            options,
            providers=["DmlExecutionProvider", "CPUExecutionProvider"],
        )
        if session.get_providers()[0] != "DmlExecutionProvider":
            raise RuntimeError(f"CosyVoice3 could not accelerate {name} with DirectML.")
        voice.s[name] = session
    return voice


def compact_speech_pauses(samples, sample_rate: int):
    import numpy as np

    frame_size = max(1, round(sample_rate * 0.010))
    frame_count = len(samples) // frame_size
    if frame_count == 0:
        return samples

    frames = samples[:frame_count * frame_size].reshape(frame_count, frame_size)
    quiet = np.max(np.abs(frames), axis=1) < 10 ** (-42 / 20)
    if quiet.all():
        return samples

    boundaries = np.flatnonzero(np.diff(np.r_[False, quiet, False])) * frame_size
    minimum_pause = round(sample_rate * 0.110)
    retained_half = round(sample_rate * 0.030)
    edge_silence = round(sample_rate * 0.045)
    fade_size = max(1, round(sample_rate * 0.005))
    fade = np.linspace(0, 1, fade_size, dtype=samples.dtype)
    parts = []
    cursor = 0
    for start, end in boundaries.reshape(-1, 2):
        if end - start < minimum_pause:
            continue
        if start == 0:
            cursor = end - edge_silence
        elif end == frame_count * frame_size:
            parts.append(samples[cursor:start + edge_silence])
            cursor = end
        else:
            left = start + retained_half
            right = end - retained_half
            parts.append(samples[cursor:left - fade_size])
            parts.append(samples[left - fade_size:left] * (1 - fade) + samples[right:right + fade_size] * fade)
            cursor = right + fade_size

    if not parts and cursor == 0:
        return samples
    parts.append(samples[cursor:])
    return np.concatenate(parts)


def synthesize_cosyvoice3(root: Path, text: str, output: Path) -> None:
    import soundfile as sf

    runtime = os.environ.get("CODEX_COSYVOICE3_DIRECTML")
    voice = load_cosyvoice3(root / "models/CosyVoice3-ONNX", Path(runtime) if runtime else None)
    reference, sample_rate = sf.read(root / "reference.wav", dtype="float32")
    transcript = (root / "reference.txt").read_text(encoding="utf-8").strip()
    samples, sample_rate = voice(prepare_mixed_speech(text), reference, sample_rate, transcript, seed=42)
    sf.write(output, compact_speech_pauses(samples, sample_rate), sample_rate)


def render_speech(root: Path, text: str, volume: int, engine: str, output: Path) -> None:
    minimum_pause, retained_pause = (0.080, 0.040) if engine == "M5-TTS" else (0.090, 0.045)
    shorten_pauses = (
        f"silenceremove=stop_periods=-1:stop_duration={minimum_pause}:stop_threshold=-43dB:"
        f"stop_silence={retained_pause}:detection=peak:window=0.012"
    )
    with tempfile.TemporaryDirectory(prefix="codex-voice-synthesis-") as folder:
        raw = Path(folder) / "speech.wav"
        if engine == "FireRedTTS3":
            synthesize_firered(root, text, raw)
        elif engine == "M5-TTS":
            synthesize_m5(root, normalize_for_speech(text), raw)
        elif engine == "CosyVoice3":
            synthesize_cosyvoice3(root, text, raw)
            shorten_pauses = "anull"
        else:
            raise ValueError(f"Unsupported voice engine: {engine}")
        subprocess.run(
            [root.parent / "qwen/ffmpeg.exe", "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
             "-i", raw, "-af", f"atempo=1.14,{shorten_pauses},volume={volume / 100}",
             "-ar", "24000", "-ac", "1", "-c:a", "pcm_s16le", output],
            stdout=subprocess.DEVNULL, check=True, timeout=15,
        )


def main() -> None:
    os.environ["HF_HUB_OFFLINE"] = "1"
    os.environ["TRANSFORMERS_OFFLINE"] = "1"
    render_speech(
        Path(__file__).resolve().parent,
        os.environ["CODEX_VOICE_SENTENCE"],
        int(os.environ["CODEX_VOICE_VOLUME"]),
        os.environ["CODEX_VOICE_ENGINE"],
        Path(sys.argv[1]),
    )


if __name__ == "__main__":
    main()
