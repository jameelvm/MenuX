#!/bin/sh
# LocalStack "ready" hook. The copy loop starts only after a complete restore: starting it on a
# half-restored store would delete the saved files that were not put back yet.
set -eu
PYTHON=/opt/code/localstack/.venv/bin/python
rm -f /tmp/menux-s3-restored
"$PYTHON" /opt/menux/s3_persistence.py restore
touch /tmp/menux-s3-restored
nohup "$PYTHON" /opt/menux/s3_persistence.py watch >/tmp/menux-s3-watch.log 2>&1 &
