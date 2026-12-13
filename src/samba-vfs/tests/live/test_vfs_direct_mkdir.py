# SPDX-License-Identifier: GPL-3.0-or-later
# SPDX-FileCopyrightText: 2026 Kaimo File Server
"""`vfs mkdir use tmp name = no`: mkdirat receives the final directory name.

Needed on file systems without RENAME_NOREPLACE. By default smbd creates a temporary name and renames it, so the module's own
mkdirat path (authorization context, event) only runs with this option.
"""

from __future__ import annotations

import pytest

import kaimo_testlib as kt
from kaimo_testlib import P

SHARE_OPTIONS = {"vfs mkdir use tmp name": "no"}


@pytest.mark.parametrize("path", ["newdir", "parent/child"])
def test_direct_mkdir_creates_and_reports_final_path(s, path):
    s.directory("parent")
    result = s.smb(f"mkdir {path}")
    assert result.returncode == 0, s.details(result)
    assert (s.share / path).is_dir()
    events = s.authd.seen(P.OP_MKDIR)
    assert {e["path"] for e in events} == {path}, s.details(result)
    assert all(e["user"] == s.samba.user and e["share"] == "data" for e in events)
    # The option really took effect: no temporary name reached the next layer.
    log = s.new_log()
    assert "KT|mkdirat|ok|" in log and "KT|renameat|" not in log


def test_direct_mkdir_denied_creates_nothing(s):
    s.authd.on(
        P.OP_OPEN,
        lambda r: kt.deny() if r["path"] == "newdir" else kt.default_handler(r),
    )
    result = s.smb("mkdir newdir")
    assert "NT_STATUS_ACCESS_DENIED" in result.output, s.details(result)
    assert not (s.share / "newdir").exists()
    assert s.authd.seen(P.OP_MKDIR) == []
