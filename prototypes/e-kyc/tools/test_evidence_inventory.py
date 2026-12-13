"""The inventory must notice a capture that is missing or altered. Synthetic files in a temporary folder only."""
import evidence_inventory as inv


def stored(storage, key, payload=b"synthetic"):
    path = storage / key
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(inv.MAGIC + bytes(inv.OVERHEAD - len(inv.MAGIC)) + payload)
    return path


def record(key, size=len(b"synthetic"), current="0", status="COMPLETED", review="NOT_REQUIRED"):
    return {"captureId": key, "sessionReference": "KYC-TEST", "sessionStatus": status, "reviewStatus": review,
            "evidenceType": "SELFIE", "isCurrent": current, "capturedAt": "2026-01-01T00:00:00", "storageKey": key,
            "recordedBytes": str(size), "recordedPictureSha256": ""}


def rows_for(tmp_path, *records):
    return inv.build_rows(list(records), str(tmp_path))


def test_intact_files_verify_clean(tmp_path):
    stored(tmp_path, "selfies/a/1.enc")
    rows = rows_for(tmp_path, record("selfies/a/1.enc"))
    assert rows[0]["result"] == "OK" and rows[0]["inAuditSet"] == "yes"
    assert inv.verify(rows, str(tmp_path)) == []


def test_missing_file_is_reported_at_build_and_at_verify(tmp_path):
    path = stored(tmp_path, "selfies/a/1.enc")
    rows = rows_for(tmp_path, record("selfies/a/1.enc"))
    path.unlink()
    assert inv.verify(rows, str(tmp_path)) == [("selfies/a/1.enc", "MISSING")]
    assert rows_for(tmp_path, record("selfies/a/1.enc"))[0]["result"] == "MISSING"


def test_altered_file_is_reported_even_when_its_size_is_unchanged(tmp_path):
    path = stored(tmp_path, "selfies/a/1.enc")
    rows = rows_for(tmp_path, record("selfies/a/1.enc"))
    data = bytearray(path.read_bytes())
    data[-1] ^= 1
    path.write_bytes(bytes(data))
    assert inv.verify(rows, str(tmp_path)) == [("selfies/a/1.enc", "ALTERED")]


def test_wrong_size_and_unencrypted_files_are_not_ok(tmp_path):
    stored(tmp_path, "selfies/a/1.enc")
    (tmp_path / "selfies/a/2.enc").write_bytes(b"plain picture")
    rows = rows_for(tmp_path, record("selfies/a/1.enc", size=999), record("selfies/a/2.enc"))
    assert [r["result"] for r in rows] == ["SIZE_MISMATCH", "NOT_ENCRYPTED"]


def test_a_reference_outside_the_folder_is_refused(tmp_path):
    assert rows_for(tmp_path, record("../outside.enc"))[0]["result"] == "BAD_REFERENCE"


def test_audit_set_excludes_current_and_still_waiting_captures(tmp_path):
    rows = rows_for(tmp_path, record("selfies/a/1.enc", current="1"),
                    record("selfies/a/2.enc", status="MANUAL_REVIEW", review="PENDING"),
                    record("selfies/a/3.enc", status="EXPIRED", review="INFO_REQUESTED"),
                    record("selfies/a/4.enc", status="FAILED", review="REJECTED"))
    assert [r["inAuditSet"] for r in rows] == ["no", "no", "no", "yes"]
