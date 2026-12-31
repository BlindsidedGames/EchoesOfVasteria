"""Fast checks for the Unity project. Run at the repository root."""
import json
from pathlib import Path
import re
import subprocess
import sys

base = sys.argv[1] if len(sys.argv) > 1 else "origin/main"
errors = []


def previous(path):
    return subprocess.check_output(["git", "show", f"{base}:{path.as_posix()}"]).decode("utf-8-sig")


def read(path):
    return path.read_text(encoding="utf-8-sig")


def schema(text):
    return int(re.search(r"const int CurrentSchemaVersion = (\d+);", text)[1])


save = Path("Assets/Scripts/Blindsided/SaveData")
data = save / "GameData.cs"
current = schema(read(data))
if current < schema(previous(data)):
    errors.append("Save schema moved backwards")
runner = read(save / "Migrations/SaveMigrationRunner.cs")
for version in range(12, current + 1):
    matches = list((save / "Migrations").glob(f"Migration_SchemaV{version}[!0-9]*.cs"))
    if not any(f"new {p.stem}(" in runner for p in matches):
        errors.append(f"Missing registered migration for schema {version}")


def ids(text):
    return re.findall(r"^  - m_Id: (\d+)", text, re.M)


for folder, table in (("Town", "TownUI"), ("Quests", "Quests"), ("Wiki", "Wiki")):
    root = Path("Assets/Localization/Tables") / folder
    shared = root / f"{table} Shared Data.asset"
    keys = ids(read(shared))
    if not keys or len(set(keys)) != len(keys):
        errors.append(f"{shared} has duplicate or missing IDs")
    new_keys = set(keys) - set(ids(previous(shared)))
    for locale in ("de", "en", "es-419", "fr", "ja", "pt-BR", "ru", "zh-CN"):
        path = root / f"{table}_{locale}.asset"
        entries = ids(read(path))
        # Existing fallback keys may lack a translation. Reject new gaps.
        missing = (new_keys | (set(ids(previous(path))) & set(keys))) - set(entries)
        if missing or len(set(entries)) != len(entries) or set(entries) - set(keys):
            errors.append(f"{path} has duplicate, orphaned or missing entries {sorted(missing)}")

for name in ("manifest", "packages-lock"):
    json.loads(read(Path(f"Packages/{name}.json")))["dependencies"]

for folder in ("Assets/Scripts", "Assets/Tests"):
    for script in Path(folder).rglob("*.cs"):
        if not script.with_suffix(".cs.meta").is_file():
            errors.append(f"Missing metadata for {script}")

if errors:
    sys.exit("\n".join(errors))
print(f"Verified schema {current}, locale IDs in 24 tables, package manifests and script metadata.")
