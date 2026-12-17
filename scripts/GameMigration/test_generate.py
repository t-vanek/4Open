import json
import os
import tempfile
import unittest
from pathlib import Path

from generate import MODEL, OUTPUT, generate


class GameMigrationTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.model = json.loads(MODEL.read_text(encoding="utf-8"))
        self.declaration = self.root / "model.json"
        self.output = self.root / "generated"

    def test_clean_generation_matches_reviewed_files_and_replay_writes_nothing(self):
        generate(check=True)
        generate(MODEL, self.output)
        files = list(self.output.iterdir())
        self.assertEqual({f.name for f in files}, {"LegacyCharacter.g.cs", "legacy_character.v1.sql"})
        for path in files:
            self.assertEqual(path.read_text(encoding="utf-8"), (OUTPUT / path.name).read_text(encoding="utf-8"))
            os.utime(path, (1000000000, 1000000000))
        # Object property order in JSON is immaterial, including the source parameter order.
        self.declaration.write_text(json.dumps(self.model, sort_keys=True), encoding="utf-8")
        generate(self.declaration, self.output)
        self.assertTrue(all(f.stat().st_mtime == 1000000000 for f in files))
        ddl = (self.output / "legacy_character.v1.sql").read_text(encoding="utf-8")
        self.assertEqual(1, ddl.count(";"))
        self.assertIn("CREATE TABLE game.legacy_character (", ddl)
        self.assertIn("PRIMARY KEY (world_id, group_id, character_id)", ddl)
        self.assertNotRegex(ddl.upper(), r"\b(ALTER|DROP|TRUNCATE|UPDATE|DELETE|CASCADE|EXECUTE|REPLACE)\b")

    def test_invalid_or_incompatible_declarations_never_write_files(self):
        names = self.model["columns"]
        for patch in (
            {"schema": "identity"}, {"schema": "game.public"}, {"table": "other"},
            {"table": "legacy_character; DROP SCHEMA game"}, {"version": 2}, {"version": True},
            {"source": "other.dbo.TCHARTABLE"}, {"groupSource": "TGROUP.bGroupID"},
            {"key": ["world_id", "character_id"]}, {"concurrency": "hp"},
            {"sql": "TRUNCATE game.legacy_character"}, {"columns": {}},
            {"columns": dict(names, dwHP="hp); DROP TABLE game.legacy_character; --")},
            {"columns": dict(names, dwHP="map_id")}, {"columns": dict(names, dwHP="revision")},
            {"columns": dict(names, dwCharID="new_id")}, {"columns": dict(names, szNAME="name")},
        ):
            with self.subTest(patch=patch):
                self.declaration.write_text(json.dumps(self.model | patch), encoding="utf-8")
                with self.assertRaises(ValueError):
                    generate(self.declaration, self.output)
                self.assertFalse(self.output.exists())

    def test_rejects_duplicate_json_fields_before_interpreting_the_target(self):
        self.declaration.write_text('{"schema":"public",' + json.dumps(self.model)[1:], encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "duplicate key"):
            generate(self.declaration, self.output)
        self.assertFalse(self.output.exists())

    def test_swapping_two_equally_wide_columns_cannot_silently_change_a_v1_conversion(self):
        self.model["columns"].update(dwHP="mp", dwMP="hp")
        self.declaration.write_text(json.dumps(self.model), encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "incompatible"):
            generate(self.declaration, self.output)
        self.assertFalse(self.output.exists())

    def test_check_is_read_only_and_normal_generation_never_overwrites_a_changed_v1(self):
        with self.assertRaisesRegex(ValueError, "missing"):
            generate(MODEL, self.output, check=True)
        self.assertFalse(self.output.exists())
        self.output.mkdir()
        draft = self.output / "legacy_character.v1.sql"
        draft.write_text("-- pending review", encoding="utf-8")
        for check in (True, False):
            with self.assertRaisesRegex(ValueError, "differs"):
                generate(MODEL, self.output, check=check)
            self.assertEqual([draft], list(self.output.iterdir()))
            self.assertEqual("-- pending review", draft.read_text(encoding="utf-8"))


if __name__ == "__main__":
    unittest.main()
