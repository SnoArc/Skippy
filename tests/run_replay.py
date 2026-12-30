"""Plays the chats in tests/fixtures/replay through Skippy (developer build) and compares the result with expected/.

  python tests/run_replay.py <Skippy.exe> [--update] [--only name] [--out folder]

No AI, no server and no file is touched: answers and tool results come from the scenario files. --update writes the
current behaviour as the expected one: read the diff before committing it.
"""
import argparse, difflib, os, pathlib, subprocess, sys, tempfile

HERE = pathlib.Path(__file__).resolve().parent / "fixtures" / "replay"


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("exe")
    ap.add_argument("--update", action="store_true")
    ap.add_argument("--only", default="")
    ap.add_argument("--out", default="")
    a = ap.parse_args()
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    out = pathlib.Path(a.out or tempfile.mkdtemp(prefix="skippy_replay_"))
    out.mkdir(parents=True, exist_ok=True)
    env = dict(os.environ, SKIPPY_TEST_PROFILE="replay", QT_QPA_PLATFORM="offscreen")   # no windows on the screen
    failed = 0
    for sc in sorted(HERE.glob("*.json")):
        if a.only and a.only != sc.stem:
            continue
        got = out / sc.name
        got.unlink(missing_ok=True)
        try:
            code = subprocess.run([str(pathlib.Path(a.exe).resolve()), "--test-replay", str(sc), str(got)], env=env, timeout=60).returncode
        except subprocess.TimeoutExpired:
            code = "timeout"
        if not got.exists():
            print(f"FAIL {sc.stem}: Skippy wrote nothing (exit {code})")
            failed += 1
            continue
        text = got.read_text(encoding="utf-8")
        want = HERE / "expected" / sc.name
        if a.update:
            want.parent.mkdir(exist_ok=True)
            want.write_text(text, encoding="utf-8", newline="\n")
        expected = want.read_text(encoding="utf-8") if want.exists() else ""
        if code != 0 or text != expected:
            failed += 1
            print(f"FAIL {sc.stem} (exit {code})")
            for line in list(difflib.unified_diff(expected.splitlines(), text.splitlines(), "expected", "now", lineterm="", n=1))[:40]:
                print("   ", line[:300])
        else:
            print(f"ok   {sc.stem}")
    print(f"{failed} failed" if failed else "all replays are the same")
    return 1 if failed else 0


sys.exit(main())
