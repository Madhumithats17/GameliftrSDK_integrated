"""Live-endpoint validation script for `hierarchy.children` using the Python GameLifter SDK.

Run against a running Unity Editor Play Mode or Development APK (after `adb forward tcp:8342 tcp:8342`):
    python PythonTests/test_hierarchy_children.py --url ws://127.0.0.1:8342/gamelifter --token <QA_TOKEN>
"""

from __future__ import annotations

import argparse
import sys

from gamelifter import UnityClient, UnityCommandError


def run_hierarchy_checks(url: str, token: str) -> None:
    with UnityClient(url) as client:
        auth_info = client.authenticate(token)
        assert auth_info.session_id, "Expected non-empty sessionId."
        assert "hierarchy.children" in auth_info.capabilities, (
            f"Expected 'hierarchy.children' in capabilities, got {auth_info.capabilities}"
        )

        # Paginate all root GameObjects (parentId=0)
        roots = []
        offset = 0
        while True:
            page = client.get_hierarchy_children(parent_id=0, offset=offset)
            roots.extend(page.nodes)
            if not page.has_more:
                break
            assert page.next_offset > offset, "nextOffset must advance when hasMore is True."
            offset = page.next_offset

        assert len(roots) > 0, "Expected at least one root GameObject in the running Unity game."
        print(f"Discovered {len(roots)} root GameObject(s). First: {roots[0].name!r} (scene={roots[0].scene!r})")

        # Query direct children of the first root that has children, if any
        parent_with_children = next((n for n in roots if n.child_count > 0), None)
        if parent_with_children is not None:
            child_page = client.get_hierarchy_children(parent_id=parent_with_children.instance_id, offset=0)
            assert len(child_page.nodes) > 0, (
                f"Expected children for {parent_with_children.name!r} (childCount={parent_with_children.child_count})."
            )
            assert all(c.parent_id == parent_with_children.instance_id for c in child_page.nodes)
            print(
                f"Discovered {len(child_page.nodes)} child(ren) on first page of {parent_with_children.name!r}."
            )

        # Verify missing parentId returns structured NOT_FOUND error
        try:
            client.get_hierarchy_children(parent_id=-999999999, offset=0)
            raise AssertionError("Expected NOT_FOUND error for nonexistent parentId.")
        except UnityCommandError as exc:
            assert exc.error_code.startswith("NOT_FOUND"), f"Unexpected error code: {exc.error_code}"

    print("hierarchy.children live-endpoint checks PASSED.")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Validate Unity SDK hierarchy.children endpoint.")
    parser.add_argument("--url", default="ws://127.0.0.1:8342/gamelifter")
    parser.add_argument("--token", required=True)
    args = parser.parse_args(argv)
    run_hierarchy_checks(args.url, args.token)
    return 0


if __name__ == "__main__":
    sys.exit(main())
