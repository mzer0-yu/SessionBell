import os
import subprocess
import sys
import tempfile
from pathlib import Path


STYLE_INSTRUCTIONS = {
    "温柔": "Say the whole sentence in one easy breath, like a quick aside to a colleague. Keep the words in the title connected. Relaxed, slightly smiling, in your everyday voice.",
    "轻快": "Give a friend a quick heads-up in one connected phrase. Bright and conversational, with an easy rhythm and a short, offhand ending.",
    "沉稳": "Give a quick, quiet update in one connected phrase. Say the title naturally, with each word flowing into the next.",
}
SHORTEN_PAUSES = (
    "silenceremove=stop_periods=-1:stop_duration=0.080:stop_threshold=-43dB:"
    "stop_silence=0.040:detection=peak:window=0.012"
)


def main() -> None:
    root = Path(__file__).resolve().parent
    runtime = root / "build-cpu" / "Release" / "qwen-tts.exe"
    models = root / "models"
    preset = os.environ.get("CODEX_VOICE_STYLE", "温柔")
    style = STYLE_INSTRUCTIONS.get(preset, STYLE_INSTRUCTIONS["温柔"])
    speaker = "Vivian" if preset == "轻快" else "Serena"
    text = os.environ["CODEX_VOICE_SENTENCE"]
    volume = int(os.environ["CODEX_VOICE_VOLUME"])

    with tempfile.TemporaryDirectory(prefix="codex-qwen-audio-") as folder:
        unscaled = Path(folder) / "speech.wav"
        subprocess.run(
            [str(runtime), "--model", str(models / "qwen-talker-1.7b-customvoice-Q4_K_M.gguf"),
             "--codec", str(models / "qwen-tokenizer-12hz-Q4_K_M.gguf"), "--speaker", speaker,
             "--lang", "Chinese", "--instruct", style, "--max-new", "384", "-o", str(unscaled)],
            input=text.encode("utf-8"), stdout=subprocess.DEVNULL, check=True, timeout=55,
        )
        subprocess.run(
            [str(root / "ffmpeg.exe"), "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
             "-i", str(unscaled), "-af", f"atempo=1.14,{SHORTEN_PAUSES},volume={volume / 100}",
             "-ac", "1", "-c:a", "pcm_s16le", sys.argv[1]],
            stdout=subprocess.DEVNULL, check=True, timeout=10,
        )


if __name__ == "__main__":
    main()
