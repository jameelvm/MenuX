"""Keeps LocalStack's S3 files across container restarts (local development only).

restore: put the saved files back.   watch: copy changes to the volume every few seconds.
Only the latest version of each file is kept, not the version history.
"""
import hashlib
import json
import os
import sys
import time

import boto3

ROOT = os.environ.get("MENUX_S3_DATA", "/var/lib/menux-s3")
INTERVAL_SECONDS = 3
HEADERS = ("ContentType", "CacheControl", "ContentEncoding", "ContentDisposition")

s3 = boto3.client(
    "s3",
    endpoint_url=os.environ.get("MENUX_S3_ENDPOINT", "http://localhost:4566"),
    region_name="us-east-1",
    aws_access_key_id="test",
    aws_secret_access_key="test",
)


def write_atomic(path, data):
    """A crash leaves the old or the new file, never half of one."""
    with open(path + ".tmp", "wb") as f:
        f.write(data)
        f.flush()
        os.fsync(f.fileno())
    os.replace(path + ".tmp", path)


def saved(bucket):
    """name -> description of every completely saved file of a bucket."""
    folder = os.path.join(ROOT, bucket)
    result = {}
    for file in os.listdir(folder):
        if file.endswith(".json"):
            with open(os.path.join(folder, file), encoding="utf-8") as f:
                result[file[:-5]] = json.load(f)
    return result


def restore():
    count = 0
    for bucket in sorted(os.listdir(ROOT)):
        if not os.path.isdir(os.path.join(ROOT, bucket)):
            continue
        s3.create_bucket(Bucket=bucket)
        s3.put_bucket_versioning(Bucket=bucket, VersioningConfiguration={"Status": "Enabled"})
        existing = set(objects(bucket))
        for info in saved(bucket).values():
            if info["key"] in existing:  # the worker was faster and wrote a newer one
                continue
            with open(os.path.join(ROOT, bucket, info["body"]), "rb") as body:
                s3.put_object(Bucket=bucket, Key=info["key"], Body=body.read(), Metadata=info["metadata"], **info["headers"])
            count += 1
    print(f"S3 files restored: {count}", flush=True)


def objects(bucket):
    """key -> stamp that changes with every write."""
    found = {}
    for page in s3.get_paginator("list_objects_v2").paginate(Bucket=bucket):
        for o in page.get("Contents", []):
            found[o["Key"]] = o["ETag"] + o["LastModified"].isoformat()
    return found


def copy_changes(seen):
    for bucket in [b["Name"] for b in s3.list_buckets()["Buckets"]]:
        folder = os.path.join(ROOT, bucket)
        os.makedirs(folder, exist_ok=True)
        current = objects(bucket)
        before = seen.setdefault(bucket, {})
        for key, stamp in current.items():
            if before.get(key) == stamp:
                continue
            try:
                o = s3.get_object(Bucket=bucket, Key=key)
            except s3.exceptions.NoSuchKey:
                continue  # deleted meanwhile; the next round sees it
            data = o["Body"].read()
            name = hashlib.sha256(key.encode()).hexdigest()
            body = f"{name}.{hashlib.sha256(data).hexdigest()[:16]}.bin"
            # Content first, then the description that points to it.
            write_atomic(os.path.join(folder, body), data)
            info = {"key": key, "body": body, "metadata": o["Metadata"], "headers": {h: o[h] for h in HEADERS if o.get(h)}}
            write_atomic(os.path.join(folder, name + ".json"), json.dumps(info).encode())
            before[key] = stamp
        kept = saved(bucket)
        for name, info in kept.items():
            if info["key"] not in current:
                os.remove(os.path.join(folder, name + ".json"))
                before.pop(info["key"], None)
        bodies = {i["body"] for i in kept.values() if i["key"] in current}
        for file in os.listdir(folder):
            if file.endswith(".bin") and file not in bodies:
                os.remove(os.path.join(folder, file))


def watch():
    seen = {}
    while True:
        try:
            copy_changes(seen)
        except Exception as error:  # e.g. LocalStack is stopping; keep what is saved and try again
            print(f"copy failed: {error}", flush=True)
        time.sleep(INTERVAL_SECONDS)


if __name__ == "__main__":
    os.makedirs(ROOT, exist_ok=True)
    {"restore": restore, "watch": watch}[sys.argv[1]]()
