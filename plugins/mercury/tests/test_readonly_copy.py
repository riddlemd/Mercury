"""Read-only copies: a machine with no group member holds a copy of each group (Mercury marks its meta), so its agents know the groups exist."""

import json
import os
import unittest

from .support import Store

from mercury import collab

GROUP = ("---\ngroup: Studio\nid: studio-1a2b3c\ngoal: Ship it.\nhome: Tower\nmembers:\n  - name: Scribe\n    profile: scribe\n    machine: Tower\n"
         "    reach: tower/scribe\n---\n")


def mark(store, group_id, read_only=True):
    path = os.path.join(store.group_dir(group_id), "meta.json")
    data = {"id": group_id, "rev": 2}
    if read_only:
        data["mirror"] = "read-only"
    with open(path, "w", encoding="utf-8") as f:
        json.dump(data, f)


class ReadOnlyCopyTests(unittest.TestCase):
    def setUp(self):
        self.store = Store()
        self.store.group_md("studio-1a2b3c", GROUP)

    def tearDown(self):
        self.store.close()

    def listed(self, host):
        tool = collab.Tool(lambda: self.store.root, lambda: "helper", hostname_fn=lambda: host)
        return json.loads(tool.run({"action": "list"}))["groups"][0]

    def test_given_a_meta_marked_read_only_when_read_then_the_group_is_a_read_only_copy(self):
        # Given
        mark(self.store, "studio-1a2b3c")
        # When
        group = collab.read_groups(self.store.root)[0]
        # Then
        self.assertTrue(group["read_only_copy"])

    def test_given_an_unmarked_meta_or_none_when_read_then_the_group_is_not_flagged(self):
        for read_only in (False, None):
            with self.subTest(read_only=read_only):
                # Given
                if read_only is not None:
                    mark(self.store, "studio-1a2b3c", read_only)
                # When
                group = collab.read_groups(self.store.root)[0]
                # Then
                self.assertFalse(group["read_only_copy"])

    def test_given_a_broken_meta_when_read_then_the_group_still_reads_and_is_not_flagged(self):
        # Given
        with open(os.path.join(self.store.group_dir("studio-1a2b3c"), "meta.json"), "w", encoding="utf-8") as f:
            f.write("{not json")
        # When
        group = collab.read_groups(self.store.root)[0]
        # Then
        self.assertEqual(group["name"], "Studio")
        self.assertFalse(group["read_only_copy"])

    def test_given_a_marked_copy_when_listed_then_it_says_read_only_even_where_a_member_name_matches(self):
        # Given
        mark(self.store, "studio-1a2b3c")
        # When
        group = self.listed("Tower")
        # Then
        self.assertEqual(group["copy"], "read-only")

    def test_given_no_mark_and_no_member_here_when_listed_then_it_is_read_only_by_identity(self):
        # Given: a copy from before Mercury marked them, on a machine no member names
        # When
        group = self.listed("Elsewhere")
        # Then
        self.assertEqual(group["copy"], "read-only")

    def test_given_a_member_machine_when_listed_then_the_copy_is_the_ordinary_mirror(self):
        # Given / When
        group = self.listed("tower.local")
        # Then
        self.assertEqual(group["copy"], "mirror")

    def test_given_a_read_only_copy_when_the_awareness_section_renders_then_the_group_line_says_so(self):
        # Given
        mark(self.store, "studio-1a2b3c")
        # When
        text = collab.awareness(self.store.root, lambda: "Tower")
        # Then
        self.assertIn("Studio", text)
        self.assertIn("(read-only copy here)", text)

    def test_given_a_member_machine_when_the_awareness_section_renders_then_there_is_no_read_only_note(self):
        # Given / When
        text = collab.awareness(self.store.root, lambda: "Tower")
        # Then
        self.assertNotIn("read-only", text)

    def test_given_many_read_only_groups_when_the_awareness_section_renders_then_it_stays_within_its_limit(self):
        # Given
        for i in range(30):
            gid = "group-%02d" % i
            self.store.group_md(gid, GROUP.replace("Studio", "Group number %d with a longer name" % i).replace("studio-1a2b3c", gid))
            mark(self.store, gid)
        # When
        text = collab.awareness(self.store.root, lambda: "Elsewhere")
        # Then
        self.assertLessEqual(len(text), collab.MAX_CHARS)
        self.assertIn("read-only copy", text)

    def test_given_a_read_only_copy_when_an_agent_asks_for_a_change_then_the_request_is_recorded_as_for_any_group(self):
        # Given
        mark(self.store, "studio-1a2b3c")
        tool = collab.Tool(lambda: self.store.root, lambda: "helper", watcher_fn=lambda *a: False, hostname_fn=lambda: "Elsewhere")
        # When
        answer = json.loads(tool.run({"action": "request", "kind": "remove_member", "group": "Studio", "member": "scribe"}, task_id="t", session_id="s"))
        # Then: the only member can't be removed (a rule of the request check), proving the copy was read as a normal group
        self.assertIn("last member", answer["error"])


if __name__ == "__main__":
    unittest.main()
