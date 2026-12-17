"""Gate D: upgrade a POPULATED database of the last committed version to the current schema, on a disposable instance.

SYNTHETIC data only. Own LocalDB instance (EKycMig); everything on disk lives in baselines/migration-test (git-ignored).
The protected databases and instances are never named, started or connected to.

Prepare once (read-only for the repository):
    git archive HEAD backend shared tests/integration | tar -x -C baselines/migration-test/old
    dotnet build baselines/migration-test/old/backend/Kyc.API
    dotnet build backend/Kyc.API
Run:
    ai-engine\\.venv\\Scripts\\python tests/p0-e2e/migration_test.py
"""
from __future__ import annotations

import hashlib
import json
import os
import secrets
import shutil
import subprocess
import sys
import time
from pathlib import Path

import httpx

ROOT = Path(__file__).resolve().parents[2]
WORK = ROOT / "baselines" / "migration-test"
OLD = WORK / "old"
STATE = WORK / "state"
INSTANCE, DATABASE = "EKycMig", "EKyc_Mig"
SERVER = rf"(localdb)\{INSTANCE}"
BEFORE = "20261213101602_DecisionEvents"  # the last committed schema
API, PROCESSING = "http://localhost:5190", "http://127.0.0.1:8110"
NEW_API_DIR, OLD_API_DIR = ROOT / "backend" / "Kyc.API", OLD / "backend" / "Kyc.API"
PYTHON = ROOT / "ai-engine" / ".venv" / "Scripts" / "python.exe"
assert INSTANCE.lower() != "mssqllocaldb" and DATABASE not in ("EKyc", "EKyc_OcrDemo", "EKyc_Local")

sys.stdout.reconfigure(encoding="utf-8")
results: list[tuple[str, str]] = []
processes: dict[str, subprocess.Popen] = {}


def passed(name: str, detail: str = "") -> None:
    results.append((name, detail))
    print(f"  ✔ {name}" + (f": {detail}" if detail else ""), flush=True)


def run(args, cwd=ROOT, env=None, check=True) -> subprocess.CompletedProcess:
    r = subprocess.run([str(a) for a in args], cwd=cwd, env=env, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if check and r.returncode:
        raise RuntimeError(f"{args[0]} {args[1] if len(args) > 1 else ''} failed ({r.returncode}):\n{(r.stdout + r.stderr)[-2000:]}")
    return r


def sql(query: str, database: str, check=True) -> list[str]:
    r = run(["sqlcmd", "-I", "-b", "-S", SERVER, "-d", database, "-y", "0", "-Q", f"SET NOCOUNT ON; {query}"], check=check)
    return [line for line in r.stdout.splitlines() if line.strip()]


def connection(database: str) -> str:
    return f"Server={SERVER};Database={database};Trusted_Connection=True;MultipleActiveResultSets=true;TrustServerCertificate=True"


def environment(database: str) -> dict:
    env = dict(os.environ)
    env.update({
        "EKYC_SERVICE_KEY": (STATE / "service.key").read_text().strip(), "EKYC_SYNTHETIC_TEST_MODE": "true",
        "ConnectionStrings__KycDatabase": connection(database), "Storage__RootPath": str(STATE / "storage"),
        "Storage__EncryptionKeyFile": str(STATE / "evidence.key"), "Jwt__KeyFile": str(STATE / "jwt.key"),
        "Seed__CredentialsFile": str(STATE / "seeded.txt"), "Seed__AdminPassword": (STATE / "admin.txt").read_text().strip(),
        "Seed__OperatorPassword": (STATE / "admin.txt").read_text().strip(), "ASPNETCORE_ENVIRONMENT": "Development",
        "ASPNETCORE_URLS": API, "Processing__BaseUrl": PROCESSING + "/", "EKYC_AI_PORT": "8110", "PYTHONUNBUFFERED": "1",
        "Liveness__Enabled": "false", "FaceMatch__Enabled": "false",
        "Retention__PurgeWorkerEnabled": "false", "RateLimiting__Enabled": "false",
    })
    return env


def start(name: str, args, cwd: Path, env: dict, ready: str, seconds: int = 240) -> bool:
    log = open(STATE / f"{name}.log", "w", encoding="utf-8")
    processes[name] = subprocess.Popen([str(a) for a in args], cwd=cwd, env=env, stdout=log, stderr=subprocess.STDOUT)
    until = time.time() + seconds
    while time.time() < until:
        if processes[name].poll() is not None:
            return False
        try:
            if httpx.get(ready, timeout=5).status_code == 200:
                return True
        except httpx.HTTPError:
            pass
        time.sleep(1)
    return False


def stop(name: str) -> None:
    p = processes.pop(name, None)
    if p and p.poll() is None:
        run(["taskkill", "/PID", p.pid, "/T", "/F"], check=False)
        p.wait(timeout=30)


def start_api(directory: Path, database: str, name="api") -> bool:
    return start(name, ["dotnet", directory / "bin" / "Debug" / "net10.0" / "Kyc.API.dll"], directory, environment(database), API + "/health", 150)


def sign_in(client: httpx.Client, user: str, password: str) -> dict:
    r = client.post("/api/auth/login", json={"userName": user, "password": password})
    assert r.status_code == 200, f"sign-in {user}: {r.status_code}"
    return {"Authorization": f"Bearer {r.json()['accessToken']}"}


def columns(database: str) -> dict[str, list[str]]:
    rows = sql("SELECT t.name + '|' + c.name FROM sys.tables t JOIN sys.columns c ON c.object_id = t.object_id "
               "WHERE t.name <> '__EFMigrationsHistory' AND TYPE_NAME(c.system_type_id) <> 'timestamp' ORDER BY t.name, c.column_id", database)
    found: dict[str, list[str]] = {}
    for row in rows:
        table, column = row.split("|")
        found.setdefault(table, []).append(column)
    return found


def snapshot(database: str, shape: dict[str, list[str]]) -> dict[str, tuple[int, str]]:
    """Row count and a digest of every row, over exactly the columns of the old schema."""
    taken = {}
    for table, names in shape.items():
        chosen = ", ".join(f"t.[{n}]" for n in names)
        rows = sorted(sql(f"SELECT (SELECT {chosen} FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES) FROM [{table}] t", database))
        taken[table] = (len(rows), hashlib.sha256("\n".join(rows).encode()).hexdigest())
    return taken


def history(database: str) -> list[str]:
    return sql("SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId", database)


def migrate(database: str, target: str | None = None, check=True):
    args = ["dotnet", "ef", "database", "update", *([target] if target else []), "--no-build", "--connection", connection(database),
            "--project", "Kyc.API"]
    return run(args, cwd=ROOT / "backend", env=environment(database), check=check)


def backup(database: str, file: Path) -> None:
    sql(f"BACKUP DATABASE [{database}] TO DISK = '{file}' WITH INIT", "master")


def restore(file: Path, database: str) -> None:
    names = sql(f"RESTORE FILELISTONLY FROM DISK = '{file}'", "master")
    logical = [n.split()[0] for n in names]
    moves = ", ".join(f"MOVE '{n}' TO '{STATE / 'db' / (database + ('.mdf' if i == 0 else '_log.ldf'))}'" for i, n in enumerate(logical[:2]))
    sql(f"RESTORE DATABASE [{database}] FROM DISK = '{file}' WITH {moves}, REPLACE", "master")


def complete_journey(client: httpx.Client) -> None:
    """One applicant through the old version's default workflow to the result station, with synthetic pictures."""
    sys.path.insert(0, str(ROOT / "ai-engine"))
    from tests.fixtures.synthetic_cards import card_bytes
    from tests.fixtures.synthetic_faces import face_jpeg

    body = client.post("/api/kyc/sessions").json()
    sid, headers = body["session"]["id"], {"X-KYC-Session-Token": body["accessToken"]}
    client.post(f"/api/kyc/sessions/{sid}/start", headers=headers, json={"cameraCount": 1, "width": 1280, "height": 720}).raise_for_status()
    for kind, picture in (("DOCUMENT_FRONT", card_bytes("AADHAAR", "FRONT")), ("DOCUMENT_BACK", card_bytes("AADHAAR", "BACK")),
                          ("SELFIE", face_jpeg())):
        r = client.post(f"/api/kyc/sessions/{sid}/capture", headers=headers, data={"captureType": kind},
                        files={"file": ("capture.jpg", picture, "image/jpeg")})
        assert r.is_success, f"{kind}: {r.status_code} {r.text[:300]}"
    state = client.get(f"/api/kyc/sessions/{sid}", headers=headers).json()
    assert state["status"] == "MANUAL_REVIEW", state["status"]


def populate() -> dict:
    """Synthetic cases made by the OLD version through its own API, including an exception request still waiting."""
    env = environment(DATABASE)
    env.update({"EKYC_BASE_URL": API, "EKYC_PROCESSING_URL": PROCESSING, "EKYC_ADMIN_USER": "admin",
                "EKYC_ADMIN_PASSWORD": env["Seed__AdminPassword"]})
    env["PYTHONPATH"] = str(ROOT / "ai-engine")
    test = OLD / "tests" / "integration" / "test_p0_containment_live.py"
    # The old test imports the fixtures relative to its own folder; point it at the current ones.
    text = test.read_text(encoding="utf-8").replace('sys.path.insert(0, str(ROOT / "ai-engine"))', f'sys.path.insert(0, r"{ROOT / "ai-engine"}")')
    test.write_text(text, encoding="utf-8")
    r = run([PYTHON, "-m", "pytest", "-q", "-p", "no:cacheprovider", test], cwd=OLD, env=env, check=False)
    summary = (r.stdout.strip().splitlines() or [""])[-1]
    passed("old version created synthetic cases through its own API", summary)

    with httpx.Client(base_url=API, timeout=120) as client:
        admin = sign_in(client, "admin", env["Seed__AdminPassword"])
        for _ in range(4):
            complete_journey(client)
        queue = client.get("/api/reviews/queue?pageSize=100", headers=admin).json()["items"]
        usable = [q for q in queue if q.get("documentType") != "DRIVING_LICENSE"]
        assert len(usable) >= 3, f"only {len(usable)} cases waiting"
        cases = {"pending_exception": usable[0]["sessionId"], "rejected": usable[1]["sessionId"], "untouched": usable[2]["sessionId"]}

        def act(case: str, action: str, **extra):
            detail = client.get(f"/api/admin/sessions/{case}", headers=admin).json()
            refs = [e["id"] for e in detail["evidence"] if e["isCurrent"] and not e["deletedAt"]]
            r = client.post(f"/api/reviews/{case}/actions", headers=admin, json={
                "action": action, "comment": "No approved method can verify this case, so every image was examined side by side",
                "evidenceRefs": refs, **extra})
            assert r.is_success, f"{action}: {r.status_code} {r.text[:300]}"

        act(cases["pending_exception"], "COMMENT")
        act(cases["pending_exception"], "REQUEST_EXCEPTION", reasonCategory="POLICY_EXCEPTION")
        act(cases["rejected"], "REJECT", reasonCategory="DOCUMENT_MISMATCH")
        first = client.get(f"/api/admin/sessions/{cases['untouched']}", headers=admin).json()["evidence"][0]
        content = client.get(f"/api/admin/sessions/{cases['untouched']}/evidence/{first['id']}", headers=admin)
        assert content.status_code == 200
        cases["evidence"] = (first["id"], hashlib.sha256(content.content).hexdigest())
    passed("old version recorded a comment, a waiting exception request and a rejection", f"{len(queue)} cases were waiting")
    return cases


def check_new_version(cases: dict) -> None:
    env = environment(DATABASE)
    password = env["Seed__AdminPassword"]
    assert start_api(NEW_API_DIR, DATABASE), "the current version did not start on the upgraded database"
    passed("current version starts on the upgraded database")
    with httpx.Client(base_url=API, timeout=180) as client:
        admin = sign_in(client, "admin", password)
        evidence_id, digest = cases["evidence"]
        content = client.get(f"/api/admin/sessions/{cases['untouched']}/evidence/{evidence_id}", headers=admin)
        assert content.status_code == 200 and hashlib.sha256(content.content).hexdigest() == digest
        passed("an image stored by the old version decrypts to the same bytes")
        for name in ("pending_exception", "rejected", "untouched"):
            for path in (f"/api/admin/sessions/{cases[name]}", f"/api/reviews/{cases[name]}", f"/api/reviews/{cases[name]}/decision",
                         f"/api/reviews/{cases[name]}/assessments"):
                r = client.get(path, headers=admin)
                assert r.status_code == 200, f"{path}: {r.status_code} {r.text[:200]}"
        assert client.get(f"/api/reviews/{cases['rejected']}/decision", headers=admin).json()["caseState"] == "REJECTED"
        passed("old cases, review history and decision events are readable")

    # The request made before the upgrade: nobody may approve it on a footing that has since changed.
    stop("api")
    dll = NEW_API_DIR / "bin" / "Debug" / "net10.0" / "Kyc.API.dll"
    run(["dotnet", dll, "staff", "set-person", "admin", "MIG-ADMIN"], cwd=NEW_API_DIR, env=env)
    out = run(["dotnet", dll, "staff", "create-approver", "mig.approver", "MIG-APPROVER", "Migration Approver"], cwd=NEW_API_DIR, env=env).stdout
    approver_password = out.split("not stored): ")[1].split()[0]
    passed("staff commands work on the upgraded database")
    assert start_api(NEW_API_DIR, DATABASE)
    with httpx.Client(base_url=API, timeout=180) as client:
        admin, approver = sign_in(client, "admin", password), sign_in(client, "mig.approver", approver_password)
        case = cases["pending_exception"]
        refs = [e["id"] for e in client.get(f"/api/admin/sessions/{case}", headers=admin).json()["evidence"] if e["isCurrent"] and not e["deletedAt"]]

        def act(who, action, **extra):
            return client.post(f"/api/reviews/{case}/actions", headers=who, json={
                "action": action, "comment": "I examined every image again and the explanation still holds for this case",
                "evidenceRefs": refs, **extra})

        first = act(approver, "APPROVE_EXCEPTION")
        if first.is_success:
            passed("the request made before the upgrade was approved unchanged")
        else:
            assert first.json().get("code") == "EXCEPTION_CHECKS_CHANGED", first.text[:300]
            passed("a request made before the upgrade cannot be approved", "EXCEPTION_CHECKS_CHANGED: newer checks have not passed")
            for who, action, extra in ((admin, "CANCEL_EXCEPTION", {}), (admin, "REQUEST_EXCEPTION", {"reasonCategory": "POLICY_EXCEPTION"}),
                                       (approver, "APPROVE_EXCEPTION", {})):
                r = act(who, action, **extra)
                assert r.is_success, f"{action}: {r.status_code} {r.text[:300]}"
            passed("withdrawn, made again and approved by the second approver")
        assert client.get(f"/api/reviews/{case}/decision", headers=admin).json()["caseState"] == "APPROVED"
        r = client.post("/api/kyc/sessions")
        assert r.status_code == 201, r.text[:200]
        passed("a new session can be created")
    stop("api")


def main() -> int:
    assert (OLD_API_DIR / "bin" / "Debug" / "net10.0" / "Kyc.API.dll").exists(), "prepare the old build first (see the top of this file)"
    if STATE.exists():
        shutil.rmtree(STATE)
    for folder in (STATE / "db", STATE / "storage"):
        folder.mkdir(parents=True)
    (STATE / "admin.txt").write_text("Mig!" + secrets.token_hex(16))
    (STATE / "service.key").write_text(secrets.token_hex(32))
    run(["sqllocaldb", "create", INSTANCE, "-s"], check=False)
    try:
        sql(f"IF DB_ID('{DATABASE}') IS NOT NULL DROP DATABASE [{DATABASE}]", "master")
        sql(f"CREATE DATABASE [{DATABASE}] ON (NAME = {DATABASE}, FILENAME = '{STATE / 'db' / (DATABASE + '.mdf')}') "
            f"LOG ON (NAME = {DATABASE}_log, FILENAME = '{STATE / 'db' / (DATABASE + '_log.ldf')}')", "master")
        assert start("processing", [PYTHON, "main.py"], ROOT / "ai-engine", environment(DATABASE), PROCESSING + "/api/v1/ocr/readiness")
        assert start_api(OLD_API_DIR, DATABASE), "the old version did not start"
        assert history(DATABASE)[-1] == BEFORE
        passed("old version created its schema", BEFORE)
        cases = populate()
        stop("api")

        shape = columns(DATABASE)
        before = snapshot(DATABASE, shape)
        backup(DATABASE, STATE / "before.bak")
        rows = sum(count for count, _ in before.values())
        passed("populated database recorded and backed up", f"{len(shape)} tables, {rows} rows")

        migrate(DATABASE)
        applied = history(DATABASE)
        added = applied[applied.index(BEFORE) + 1:]
        passed("upgrade applied", ", ".join(added))
        after = snapshot(DATABASE, shape)
        changed = [t for t in shape if before[t] != after[t]]
        # The upgrade adds the second-approver role definition; no other row may differ.
        assert not [t for t in changed if t != "Roles"], f"rows changed: {changed}"
        passed("every existing row is unchanged", f"tables with added rows: {changed or 'none'}")
        sql("DBCC CHECKCONSTRAINTS WITH ALL_CONSTRAINTS", DATABASE)
        untrusted = sql("SELECT name FROM sys.foreign_keys WHERE is_disabled = 1 OR is_not_trusted = 1 "
                        "UNION ALL SELECT name FROM sys.check_constraints WHERE is_disabled = 1", DATABASE)
        triggers = sql("SELECT name FROM sys.triggers WHERE parent_id <> 0 AND is_disabled = 0 ORDER BY name", DATABASE)
        assert not untrusted, untrusted
        assert len(triggers) >= 4, triggers
        passed("constraints trusted, triggers enabled", ", ".join(triggers))

        migrate(DATABASE)
        run(["dotnet", "ef", "migrations", "script", "--idempotent", "--no-build", "-o", STATE / "idempotent.sql", "--project", "Kyc.API"],
            cwd=ROOT / "backend", env=environment(DATABASE))
        run(["sqlcmd", "-I", "-b", "-S", SERVER, "-d", DATABASE, "-i", STATE / "idempotent.sql"])
        assert history(DATABASE) == applied and snapshot(DATABASE, shape) == after
        passed("running the upgrade again, by tool and by script, changes nothing")
        check_new_version(cases)

        # Failure: an upgrade that cannot complete must leave a truthful, recoverable database.
        broken = DATABASE + "_Fail"
        restore(STATE / "before.bak", broken)
        sql("ALTER TABLE LivenessAttempts ADD SpokenSentence int NULL", broken)
        failed = migrate(broken, check=False)
        assert failed.returncode != 0
        partial = history(broken)
        # The added column collides with ControlledTransition: history must stop just before it.
        assert partial == applied[:applied.index("20261214110836_ControlledTransition")], partial
        assert not sql("SELECT name FROM sys.columns WHERE name = 'ContractVersion' AND object_id = OBJECT_ID('AssessmentRecords')", broken)
        passed("a failing migration rolls back whole and is not recorded", f"stopped after {partial[-1]}")
        assert not start_api(NEW_API_DIR, broken, "broken"), "the API served on a half-upgraded database"
        stop("broken")
        passed("the current version refuses to start on the half-upgraded database")
        sql("ALTER TABLE LivenessAttempts DROP COLUMN SpokenSentence", broken)
        migrate(broken)
        assert history(broken) == applied
        passed("forward recovery: cause removed, upgrade run again, complete")

        # Rollback, two ways: restore the backup, or run the Down migrations (which discards what the new columns hold).
        restored = DATABASE + "_Restore"
        restore(STATE / "before.bak", restored)
        assert snapshot(restored, shape) == before
        assert start_api(OLD_API_DIR, restored), "the old version did not start on the restored backup"
        stop("api")
        passed("rollback by restore: the backup equals the original and the old version runs on it")
        migrate(broken, BEFORE)
        assert history(broken)[-1] == BEFORE and snapshot(broken, shape)["KycSessions"] == before["KycSessions"]
        assert start_api(OLD_API_DIR, broken), "the old version did not start after the Down migrations"
        stop("api")
        passed("rollback by Down migrations: old schema, old version runs", "assessment records and staff references are discarded")
        return 0
    except Exception as error:  # noqa: BLE001 - reported, then cleaned up
        print(f"  ✘ {type(error).__name__}: {str(error)[:1500]}")
        return 1
    finally:
        for name in list(processes):
            stop(name)
        (WORK / "results.json").write_text(json.dumps(results, indent=2), encoding="utf-8")
        run(["sqllocaldb", "stop", INSTANCE], check=False)
        run(["sqllocaldb", "delete", INSTANCE], check=False)
        shutil.rmtree(STATE, ignore_errors=True)
        print(f"{len(results)} checks recorded in baselines/migration-test/results.json")


if __name__ == "__main__":
    sys.exit(main())
