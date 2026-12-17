"""Emit the reviewed P3 character projection. No database access or in-place migrations."""
import argparse
import json
import sys
from dataclasses import dataclass
from pathlib import Path

HERE = Path(__file__).resolve().parent
MODEL = HERE / "legacy_character.v1.json"
OUTPUT = HERE.parents[1] / "Servers" / "FourOpen.Game.Persistence" / "Generated"


@dataclass(frozen=True)
class Column:
    name: str
    sql: str
    clr: str
    minimum: int
    maximum: int
    parameter: str
    value: str

    @property
    def prop(self):
        return "".join(part.capitalize() for part in self.name.split("_"))

    @property
    def check(self):
        if self.sql == "uuid":
            return f"{self.name} <> '00000000-0000-0000-0000-000000000000'::uuid"
        return f"{self.name} BETWEEN {self.minimum} AND {self.maximum}"

    @property
    def invalid(self):
        if self.sql == "uuid":
            return f"{self.prop} == Guid.Empty"
        if self.maximum == 2**63 - 1:
            return f"{self.prop} < {self.minimum}"
        return f"{self.prop} is < {self.minimum} or > {self.maximum}"


def unique_keys(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"duplicate key: {key}")
        result[key] = value
    return result


def columns(model):
    # Bindings follow TMap.Data/GameDatabase.SaveCharAsync, not guessed source DDL.
    # Keep parameter order independent of the order of properties in JSON.
    bindings = {
        "dwCharID": ("bigint", "long", 1, 2**32 - 1, "int dwCharID", "unchecked((uint)dwCharID)"),
        "bLevel": ("smallint", "short", 0, 255, "byte bLevel", "bLevel"),
        "wMapID": ("integer", "int", 0, 65535, "short wMapID", "unchecked((ushort)wMapID)"),
        "dwHP": ("bigint", "long", 0, 2**32 - 1, "int dwHP", "unchecked((uint)dwHP)"),
        "dwMP": ("bigint", "long", 0, 2**32 - 1, "int dwMP", "unchecked((uint)dwMP)"),
    }
    if not isinstance(model, dict) or set(model) != {
            "version", "source", "groupSource", "schema", "table", "key", "concurrency", "columns"}:
        raise ValueError("unexpected declaration shape")
    if type(model["version"]) is not int or model["version"] != 1:
        raise ValueError("only the v1 draft is supported")
    if (model["schema"], model["table"]) != ("game", "legacy_character"):
        raise ValueError("target outside game.legacy_character")
    if (model["source"] != "TGame_gsp.dbo.TCHARTABLE" or
            model["groupSource"] != "TGlobal_gsp.dbo.TGROUP.bGroupID"):
        raise ValueError("unknown source")
    names = model["columns"]
    if not isinstance(names, dict) or names.keys() != bindings.keys():
        raise ValueError("missing or unknown source column")
    if model["key"] != ["world_id", "group_id", "character_id"] or model["concurrency"] != "revision":
        raise ValueError("incompatible key or concurrency token")
    # Pin semantic identities even on a clean build. HP and MP have the same storage type.
    if names != {"dwCharID": "character_id", "bLevel": "level", "wMapID": "map_id", "dwHP": "hp", "dwMP": "mp"}:
        raise ValueError("incompatible v1 column mapping")
    return [
        Column("world_id", "uuid", "Guid", 0, 0, "Guid worldId", "worldId"),
        Column("group_id", "smallint", "short", 1, 255, "byte groupId", "groupId"),
        *(Column(names[key], *binding) for key, binding in bindings.items()),
        Column(model["concurrency"], "bigint", "long", 1, 2**63 - 1, "", "1"),
    ]


def render(model):
    fields = columns(model)
    schema, table = model["schema"], model["table"]
    token = model["concurrency"]
    key = model["key"]
    row = [f"{c.name} {c.sql} NOT NULL" for c in fields]
    row.append(f"CONSTRAINT pk_{table} PRIMARY KEY ({', '.join(key)})")
    row += [f"CONSTRAINT ck_{table}_{c.name} CHECK ({c.check})" for c in fields]
    ddl = (f"-- Generated P3 draft v{model['version']}. Requires an existing isolated {schema} schema.\n"
           f"CREATE TABLE {schema}.{table} (\n    " + ",\n    ".join(row) + "\n);\n")

    properties = "\n".join(f"    public {c.clr} {c.prop} {{ get; private set; }}" for c in fields)
    values = ",\n".join(f"            {c.prop} = {c.value}" for c in fields)
    changes = [c for c in fields if c.name not in key and c.name != token]
    same = " &&\n            ".join(f"{c.prop} == {c.value}" for c in changes)
    update = "\n".join(f"        {c.prop} = {c.value};" for c in changes)
    validate = "\n".join(f'        if ({c.invalid}) throw new InvalidDataException("{table}.{c.name}");'
                         for c in fields)
    constraints = "\n".join(f'            t.HasCheckConstraint("ck_{table}_{c.name}", "{c.check}");'
                            for c in fields)
    keys = ", ".join(f"r.{c.prop}" for c in fields if c.name in key)
    mapping = []
    for c in fields:
        concurrency = ".IsConcurrencyToken()" if c.name == token else ""
        mapping.append(f'        b.Property(r => r.{c.prop}).HasColumnName("{c.name}")'
                       f'.HasColumnType("{c.sql}").ValueGeneratedNever(){concurrency};')
    mapping = "\n".join(mapping)
    code = f'''// <auto-generated by scripts/GameMigration/generate.py />
using System;
using System.IO;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FourOpen.Game.Persistence.Generated;

public sealed class LegacyCharacter
{{
    public const int ModelVersion = {model["version"]};
    public const string Source = "{model["source"]}";
    public const string GroupSource = "{model["groupSource"]}";

    private LegacyCharacter() {{ }}
{properties}

    public static LegacyCharacter FromSource({", ".join(c.parameter for c in fields if c.parameter)})
    {{
        var row = new LegacyCharacter
        {{
{values}
        }};
        row.Validate();
        return row;
    }}

    public void ApplySource({", ".join(c.parameter for c in changes)})
    {{
        if ({same}) return;
        Revision = checked(Revision + 1);
{update}
    }}

    public void Validate()
    {{
{validate}
    }}
}}

public sealed class LegacyCharacterMapping : IEntityTypeConfiguration<LegacyCharacter>
{{
    public void Configure(EntityTypeBuilder<LegacyCharacter> b)
    {{
        b.ToTable("{table}", "{schema}", t =>
        {{
{constraints}
        }});
        b.HasKey(r => new {{ {keys} }}).HasName("pk_{table}");
{mapping}
    }}
}}
'''
    return {"LegacyCharacter.g.cs": code, "legacy_character.v1.sql": ddl}


def generate(model_path=MODEL, output=OUTPUT, *, check=False):
    model = json.loads(model_path.read_text(encoding="utf-8"), object_pairs_hook=unique_keys)
    files = render(model)
    if output.is_symlink():
        raise ValueError("refusing a linked output directory")
    missing = []
    for name, content in files.items():
        path = output / name
        if path.is_symlink() or (path.exists() and path.read_text(encoding="utf-8") != content):
            raise ValueError(f"v1 artifact differs: {name}. Review compatibility before replacing it.")
        if not path.exists():
            missing.append(path)
    if check and missing:
        raise ValueError(f"missing generated artifact: {missing[0].name}")
    if missing:
        output.mkdir(parents=True, exist_ok=True)
    for path in missing:
        with path.open("x", encoding="utf-8", newline="\n") as destination:
            destination.write(files[path.name])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="compare only, without writing files")
    try:
        generate(check=parser.parse_args().check)
    except (ValueError, OSError) as exc:
        sys.exit(f"GameMigration: {exc}")
