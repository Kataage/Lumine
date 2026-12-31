import json, sys
from pathlib import Path

root = Path(sys.argv[1])
arm = sys.argv[2]
patches = json.loads(Path(__file__).with_suffix(".json").read_text(encoding="utf-8"))[arm]
for path, before, after, *n in patches:
    file = root / path
    text = file.read_text(encoding="utf-8")
    expected = n[0] if n else 1
    found = text.count(before)
    if found != expected:
        raise RuntimeError(f"{arm} {path}: count {found} != {expected}: {before[:100]}")
    file.write_text(text.replace(before, after), encoding="utf-8", newline="\n")
print(f"Applied {len(patches)} exact anchors to {arm}")
