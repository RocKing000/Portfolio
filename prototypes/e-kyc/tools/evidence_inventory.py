"""Read-only inventory of stored capture files. Nothing is decrypted, moved or changed.

  python evidence_inventory.py build  --database EKyc --storage D:\\E-KYC\\storage --out inventory.csv
  python evidence_inventory.py verify --storage D:\\E-KYC\\storage --manifest inventory.csv

build lists every capture the database says is still present, hashes the encrypted file and checks it against the record.
verify compares the files with an earlier manifest and reports anything missing, unreadable or altered.
The hash is of the file as stored (encrypted). The database's own SHA-256 is of the picture before encryption,
so checking it would need decryption, which this tool never does.
"""
import argparse
import collections
import csv
import hashlib
import os
import subprocess
import sys

MAGIC = b"EKYCENC1"
OVERHEAD = 8 + 8 + 12 + 16  # magic, key id, nonce, tag (FileEvidenceStorage)
FINISHED = {"COMPLETED", "FAILED", "CANCELLED", "EXPIRED"}
WAITING = {"PENDING", "INFO_REQUESTED"}
FIELDS = ["captureId", "sessionReference", "sessionStatus", "reviewStatus", "evidenceType", "replaced", "inAuditSet",
          "capturedAt", "storageKey", "path", "recordedBytes", "fileBytes", "fileSha256", "recordedPictureSha256", "result"]
QUERY = """SET NOCOUNT ON;
SELECT e.Id, s.Reference, s.Status, s.ReviewStatus, e.EvidenceType, e.IsCurrent,
       CONVERT(varchar(33), e.CapturedAt, 127), e.StorageKey, e.SizeBytes, e.Sha256
FROM CapturedEvidence e JOIN KycSessions s ON s.Id = e.KycSessionId
WHERE e.DeletedAt IS NULL ORDER BY s.Reference, e.CapturedAt, e.Id;"""


def inspect(storage, key):
    """(result, size, sha256) for one stored file."""
    root = os.path.realpath(storage)
    path = os.path.realpath(os.path.join(root, key))
    if not path.startswith(root + os.sep):
        return "BAD_REFERENCE", "", ""
    if not os.path.isfile(path):
        return "MISSING", "", ""
    try:
        with open(path, "rb") as f:
            data = f.read()
    except OSError:
        return "UNREADABLE", "", ""
    return ("OK" if data.startswith(MAGIC) else "NOT_ENCRYPTED"), len(data), hashlib.sha256(data).hexdigest()


def stored_files(storage):
    for folder in ("documents", "selfies"):
        for base, _, names in os.walk(os.path.join(storage, folder)):
            for name in (n for n in names if n != ".gitkeep"):
                yield os.path.relpath(os.path.join(base, name), storage).replace(os.sep, "/")


def build_rows(records, storage):
    rows = []
    for r in records:
        result, size, digest = inspect(storage, r["storageKey"])
        if result == "OK" and size != int(r["recordedBytes"]) + OVERHEAD:
            result = "SIZE_MISMATCH"
        replaced = r["isCurrent"] == "0"
        rows.append({
            **{k: r[k] for k in ("captureId", "sessionReference", "sessionStatus", "reviewStatus", "evidenceType",
                                 "capturedAt", "storageKey", "recordedBytes", "recordedPictureSha256")},
            "replaced": "yes" if replaced else "no",
            # The set named by the owner decision: replaced captures of finished sessions nobody is still reviewing.
            "inAuditSet": "yes" if replaced and r["sessionStatus"] in FINISHED and r["reviewStatus"] not in WAITING else "no",
            "path": os.path.join(os.path.abspath(storage), r["storageKey"].replace("/", os.sep)),
            "fileBytes": size, "fileSha256": digest, "result": result,
        })
    return rows


def query(server, database):
    out = subprocess.run(["sqlcmd", "-b", "-S", server, "-d", database, "-h", "-1", "-W", "-s", "|", "-Q", QUERY],
                         capture_output=True, text=True, check=True).stdout
    names = ["captureId", "sessionReference", "sessionStatus", "reviewStatus", "evidenceType", "isCurrent",
             "capturedAt", "storageKey", "recordedBytes", "recordedPictureSha256"]
    return [dict(zip(names, line.split("|"))) for line in out.splitlines() if line.count("|") == len(names) - 1]


def verify(manifest_rows, storage):
    """Problems found, as (captureId or file, problem). Empty means every listed file is present and unchanged."""
    problems = []
    for r in manifest_rows:
        result, _, digest = inspect(storage, r["storageKey"])
        if result in ("MISSING", "UNREADABLE", "BAD_REFERENCE"):
            problems.append((r["captureId"], result))
        elif not r["fileSha256"]:
            problems.append((r["captureId"], "NOT_HASHED_IN_MANIFEST"))
        elif digest != r["fileSha256"]:
            problems.append((r["captureId"], "ALTERED"))
    return problems


def read_manifest(path):
    with open(path, newline="", encoding="utf-8") as f:
        return list(csv.DictReader(f))


def main(argv=None):
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("command", choices=["build", "verify"])
    p.add_argument("--storage", required=True)
    p.add_argument("--database")
    p.add_argument("--server", default=r"(localdb)\MSSQLLocalDB")
    p.add_argument("--out")
    p.add_argument("--manifest")
    a = p.parse_args(argv)

    if a.command == "verify":
        rows = read_manifest(a.manifest)
        problems = verify(rows, a.storage)
        audit = {r["captureId"] for r in rows if r["inAuditSet"] == "yes"}
        print(f"checked {len(rows)} captures ({len(audit)} in the audit set): {len(problems)} problem(s), "
              f"{sum(i in audit for i, _ in problems)} in the audit set")
        for item, problem in problems:
            print(f"{problem}\t{item}")
        return 1 if problems else 0

    rows = build_rows(query(a.server, a.database), a.storage)
    os.makedirs(os.path.dirname(os.path.abspath(a.out)), exist_ok=True)
    with open(a.out, "x", newline="", encoding="utf-8") as f:  # an existing manifest is never overwritten
        w = csv.DictWriter(f, FIELDS)
        w.writeheader()
        w.writerows(rows)
    referenced = {r["storageKey"] for r in rows}
    files = set(stored_files(a.storage))
    for name, group in (("all live captures", rows), ("audit set", [r for r in rows if r["inAuditSet"] == "yes"]),
                        ("other replaced captures", [r for r in rows if r["replaced"] == "yes" and r["inAuditSet"] == "no"])):
        print(f"{name}: {len(group)} {dict(collections.Counter(r['result'] for r in group))} "
              f"bytes={sum(r['fileBytes'] or 0 for r in group)}")
    print(f"duplicate references: {len(rows) - len(referenced)}")
    print(f"files with no live record: {len(files - referenced)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
