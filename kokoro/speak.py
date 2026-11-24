import os
import re
import sys
import wave
from pathlib import Path

import numpy as np
import sherpa_onnx


def prepare_text(text: str, english_lexicon: Path) -> str:
    with english_lexicon.open(encoding="utf-8") as lexicon:
        english_words = {line.split(maxsplit=1)[0] for line in lexicon if line.strip()}

    def expand_word(match: re.Match[str]) -> str:
        word = match.group()
        if word.lower() in english_words or word.isdecimal():
            return word
        parts = re.findall(r"[A-Z]+(?=[A-Z][a-z]|\d|$)|[A-Z]?[a-z]+|[A-Z]+|\d+", word)
        expanded = [part if part.lower() in english_words or part.isdecimal() else " ".join(part.lower()) for part in parts]
        return " " + " ".join(expanded) + " "

    text = text.translate(str.maketrans("", "", "「」"))
    return re.sub(r"[A-Za-z0-9]+(?:['’][A-Za-z]+)*", expand_word, text)


def main() -> None:
    model_dir = Path(__file__).resolve().parent / "kokoro-int8-multi-lang-v1_1"
    english_lexicon = model_dir / "lexicon-us-en.txt"
    kokoro = sherpa_onnx.OfflineTtsKokoroModelConfig(
        model=str(model_dir / "model.int8.onnx"),
        voices=str(model_dir / "voices.bin"),
        tokens=str(model_dir / "tokens.txt"),
        lexicon=f"{english_lexicon},{model_dir / 'lexicon-zh.txt'}",
    )
    config = sherpa_onnx.OfflineTtsConfig(
        model=sherpa_onnx.OfflineTtsModelConfig(kokoro=kokoro, num_threads=2),
        rule_fsts=str(model_dir / "number-zh.fst"),
    )
    if not config.validate():
        raise RuntimeError("The Kokoro model files are incomplete.")

    speaking_styles = {
        "温柔": (0, 0.96),
        "轻快": (0, 1.07),
        "沉稳": (58, 0.94),
    }
    speaker, speed = speaking_styles.get(os.environ["CODEX_VOICE_STYLE"], speaking_styles["温柔"])
    tts = sherpa_onnx.OfflineTts(config)
    text = prepare_text(os.environ["CODEX_VOICE_SENTENCE"], english_lexicon)
    audio = tts.generate(text, sid=speaker, speed=speed)
    waveform = np.asarray(audio.samples, dtype=np.float32)
    if waveform.size == 0 or not np.all(np.isfinite(waveform)):
        raise RuntimeError("Kokoro returned invalid audio.")

    volume = int(os.environ["CODEX_VOICE_VOLUME"])
    samples = np.rint(np.clip(waveform, -1, 1) * (32767 * volume / 100)).astype("<i2")
    with wave.open(sys.argv[1], "wb") as output:
        output.setnchannels(1)
        output.setsampwidth(2)
        output.setframerate(audio.sample_rate)
        output.writeframes(samples.tobytes())


if __name__ == "__main__":
    main()
