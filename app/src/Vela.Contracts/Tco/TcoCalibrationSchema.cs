using System.Text.Json;

namespace Vela.Contracts.Tco;

/// <summary>Known-field check of a <c>tco.calibration/1</c> document against a copy of the SDK schema. The native parser ignores
/// unknown fields, so a misspelled clearance field would silently leave the printer's looser value; every calibration is checked here
/// first. Only field names are checked (values, types, required fields stay with the native parser); an object whose schema lists
/// no properties (<c>bias</c>) is free-form.</summary>
public static class TcoCalibrationSchema
{
    public const string Sdk = "orca-core-84406f5be6";
    /// <summary>SHA-256 of the SDK's schema file this copy was taken from.</summary>
    public const string SchemaSha256 = "8ecb712d7d465c1dd4371ac3c84e4da0627ca5e9aabefa26223d649a6e9bb7b6";

    private static readonly JsonElement Root = Parse();

    /// <summary>Dotted path of the first field the schema does not list (array items as <c>[i]</c>), or null.</summary>
    public static string? FirstUnknownField(JsonElement calibration) => Walk(calibration, Root, "");

    /// <summary>ConfigurationInvalid naming the first field the schema does not list.</summary>
    public static KernelResult CheckKnownFields(JsonElement calibration)
    {
        try
        {
            return FirstUnknownField(calibration) is { } field
                ? new(ErrorCode.ConfigurationInvalid, $"Calibration field '{field}' is not in the SDK's tco.calibration schema.")
                : new(ErrorCode.Success);
        }
        // A field name that is not valid UTF-16 (an escaped lone surrogate) cannot be read.
        catch (InvalidOperationException ex) { return new(ErrorCode.ConfigurationInvalid, "Calibration has an unreadable field name: " + ex.Message); }
    }

    public static string Text => SchemaText;

    private static string? Walk(JsonElement value, JsonElement schema, string path)
    {
        schema = Resolve(schema);
        if (value.ValueKind == JsonValueKind.Object && schema.TryGetProperty("properties", out var properties))
        {
            foreach (var property in value.EnumerateObject())
            {
                string at = path.Length == 0 ? property.Name : path + "." + property.Name;
                if (!properties.TryGetProperty(property.Name, out var child)) return at;
                if (Walk(property.Value, child, at) is { } unknown) return unknown;
            }
        }
        else if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items))
        {
            int index = 0;
            foreach (var item in value.EnumerateArray())
                if (Walk(item, items, $"{path}[{index++}]") is { } unknown) return unknown;
        }
        return null;
    }

    // Local references only (#/$defs/name), as in the schema.
    private static JsonElement Resolve(JsonElement schema)
    {
        while (schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("$ref", out var reference))
            schema = Root.GetProperty("$defs").GetProperty(reference.GetString()!["#/$defs/".Length..]);
        return schema;
    }

    private static JsonElement Parse() { using var document = JsonDocument.Parse(SchemaText); return document.RootElement.Clone(); }

    private const string SchemaText = """
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "$id": "tco.calibration/1",
  "title": "U1-TCO machine calibration",
  "description": "Machine parameters the C# host passes to the native layer. calibration_v0*.json (official, Paxx stock / balanced / aggressive) are generated from the firmware configuration by tools/derive_calibration_v0.py. Every block carries a source; measured values replace derived ones after P0. materials and bias are filled by the C# host (presets, S8).",
  "type": "object",
  "required": ["schema"],
  "properties": {
    "schema": { "const": "tco.calibration/1" },
    "firmware": {
      "type": "object",
      "properties": {
        "family": { "enum": ["official", "paxx"] },
        "version": { "type": "string" },
        "speed_tier": { "enum": ["stock", "balanced", "aggressive"], "description": "Paxx Max Speed tweak (a printer.cfg overlay that raises XY limits and tool change speeds). Always stock on official firmware." },
        "source_ref": { "type": "string", "description": "Source the values were derived from, e.g. Snapmaker/u1-klipper@<commit>." },
        "source": { "$ref": "#/$defs/source" }
      }
    },
    "kinematics": {
      "type": "object",
      "description": "Klipper [printer] limits and planner constants. The planner differs between firmware families (Paxx patches toolhead.py), so firmware_family is required.",
      "required": ["firmware_family"],
      "properties": {
        "firmware_family": { "enum": ["official", "paxx"] },
        "max_velocity": { "type": "number", "exclusiveMinimum": 0, "description": "mm/s" },
        "max_accel": { "type": "number", "exclusiveMinimum": 0, "description": "mm/s²" },
        "max_z_velocity": { "type": "number", "exclusiveMinimum": 0 },
        "max_z_accel": { "type": "number", "exclusiveMinimum": 0 },
        "square_corner_velocity": { "type": "number", "minimum": 0 },
        "minimum_cruise_ratio": { "type": "number", "minimum": 0, "maximum": 1 },
        "lookahead_flush_time_s": { "type": "number", "minimum": 0 },
        "buffer_time_start_s": { "type": "number", "minimum": 0, "description": "Idle time when motion restarts after a queue flush (M400, tool change)." },
        "instant_corner_velocity": { "type": "number", "minimum": 0, "description": "[extruder] instantaneous_corner_velocity, mm/s: limits junctions where the extrusion ratio changes." },
        "max_extrude_only_velocity": { "type": "number", "exclusiveMinimum": 0, "description": "[extruder] limit for extrude-only and retracting moves, mm/s." },
        "max_extrude_only_accel": { "type": "number", "exclusiveMinimum": 0, "description": "mm/s²" },
        "arc_resolution_mm": { "type": "number", "exclusiveMinimum": 0, "description": "[gcode_arcs] resolution: G2/G3 are split into segments of this length." },
        "source": { "$ref": "#/$defs/source" }
      }
    },
    "toolchange": {
      "type": "object",
      "description": "Time of the firmware tool change (T command), Z unchanged: base_s + per_mm_s * approach_mm with approach_mm = |x - x of the old head's dock| + |y_idle_mm - y|, valid over the printable area (y up to 271). Excludes the change_filament_gcode lift, waits and the travel back to the print, which the time model simulates from the G-code.",
      "properties": {
        "y_idle_mm": { "type": "number" },
        "fast_speed_mm_s": { "type": "number" },
        "slow_speed_mm_s": { "type": "number" },
        "grab_speed_mm_s": { "type": "number" },
        "accel_mm_s2": { "type": "number" },
        "queue_restart_s": { "type": "number", "minimum": 0 },
        "beyond_idle_s": {
      "type": "number",
      "minimum": 0,
      "description": "Added when the change starts behind y_idle_mm (the firmware retreats to y_idle first). Measured; 0 when absent."
    },
    "grab_end_offset_mm": {
      "type": "number",
      "minimum": 0,
      "description": "The picked head stops at park_x_mm + (grab_dir ? +1 : -1) * grab_end_offset_mm (horizontal grab move minus the retract). 0 when absent."
    },
    "queue_restarts": { "type": "integer", "minimum": 0, "description": "Restarts inside the T command, included in base_s." },
        "docks": {
          "type": "array",
          "items": {
            "type": "object",
            "required": ["head", "park_x_mm", "park_y_mm"],
            "properties": {
              "head": { "type": "integer", "minimum": 0, "maximum": 3, "description": "Physical head." },
              "park_x_mm": { "type": "number" },
              "park_y_mm": { "type": "number" },
              "grab_dir": { "type": "boolean" }
            }
          }
        },
        "pairs": {
          "type": "array",
          "items": {
            "type": "object",
            "required": ["from", "to", "base_s", "per_mm_s"],
            "properties": {
              "from": { "type": "integer", "minimum": 0, "maximum": 3, "description": "Physical head parked." },
              "to": { "type": "integer", "minimum": 0, "maximum": 3, "description": "Physical head picked." },
              "base_s": { "type": "number", "minimum": 0 },
              "per_mm_s": { "type": "number", "minimum": 0 },
              "fit_samples": {
            "type": "integer",
            "minimum": 0,
            "description": "Measured changes used for base_s."
          },
          "fit_residual_sd_s": {
            "type": "number",
            "minimum": 0
          },
          "fit_max_error_s": { "type": "number", "minimum": 0 }
            }
          }
        },
        "notes": { "type": "string" },
        "source": { "$ref": "#/$defs/source" }
      }
    },
    "heaters": {
      "type": "object",
      "properties": {
        "max_concurrent_heating": { "type": "integer", "minimum": 1, "description": "Heads heating at once; further M104 wait in a queue." },
        "inactive_temp_delta_c": { "type": "number", "description": "A head counts as heated once within this of its target." },
        "tail_band_c": {"type": "number", "minimum": 0, "description": "Within this of the target the PID slows the rise and the temperature closes in exponentially (tail_tau_s); an M109 then also waits for settle_slope. Absent: 0, linear up to the target (v0)."},
        "tail_tau_s": {"type": "number", "exclusiveMinimum": 0, "description": "Time constant of that exponential approach."},
        "wait_poll_s": {"type": "number", "minimum": 0, "description": "Klipper checks a waiting M109 / TEMPERATURE_WAIT once a second: a wait not done at its first check lasts whole multiples of this. Absent: 0 (exact wait, v0)."},
        "settle_delta_c": { "type": "number", "description": "M109 waits until within this of the target..." },
        "settle_slope_c_per_s": { "type": "number", "description": "...and the temperature slope is below this." },
        "min_extrude_temp_c": { "type": "number" },
        "heads": {
          "type": "array",
          "items": {
            "type": "object",
            "required": ["head"],
            "properties": {
              "head": { "type": "integer", "minimum": 0, "maximum": 3 },
              "heat_rate_c_per_s": { "type": ["number", "null"] },
              "lag_s": { "type": ["number", "null"] },
              "cool_rate_c_per_s": { "type": ["number", "null"], "description": "null until measured." }
            }
          }
        },
        "notes": { "type": "string" },
        "source": { "$ref": "#/$defs/source" }
      }
    },
    "start_sequence": {
      "type": "object",
      "properties": {
        "total_s": { "type": "number", "minimum": 0 },
        "to_first_heat_s": { "type": "number", "minimum": 0, "description": "Start up to the first M109 after BED_MESH_CALIBRATE; the rest up to the first layer is simulated. Absent: total_s covers everything up to the first layer." },
        "mesh_probe_point_s": { "type": "number", "minimum": 0 },
        "official_probe_count": { "type": "array", "items": { "type": "integer" }, "minItems": 2, "maxItems": 2 },
        "notes": { "type": "string" },
        "source": { "$ref": "#/$defs/source" }
      }
    },
"end_sequence": {"type": "object", "description": "PRINT_END: 5 mm retract, Z to 200 (below 195) or +5, PARK_EXTRUDER, G0 X5 Y5 F3000. park_s is the park; absent (v0): the macro is only a queue drain.", "properties": {"source": {"type": "string"}, "notes": {"type": "string"}, "park_s": {"type": "number", "minimum": 0}}},
    "macros": {
      "type": "object",
      "properties": {
        "preextrude": {
          "type": "object",
          "description": "SM_PRINT_PREEXTRUDE_FILAMENT with a hot nozzle: fixed_s[head] + length_mm / speed_mm_s.",
          "properties": {
            "fixed_s": { "type": "array", "items": { "type": "number" }, "minItems": 4, "maxItems": 4 },
            "speed_mm_s": { "type": "number" },
            "first_length_mm": { "type": "number" },
            "soft_length_mm": { "type": "number" },
            "soft_speed_mm_s": { "type": "number" },
            "first_use_runs": {"type": "boolean", "description": "Whether SM_PRINT_PREEXTRUDE_FILAMENT without FORCE runs. The firmware skips it for heads outside the print task extruders_used (print_stats.py), as for files uploaded through Moonraker. Absent: runs (v0)."}
          }
        },
        "notes": { "type": "string" },
        "source": { "$ref": "#/$defs/source" }
      }
    },
    "materials": { "$ref": "#/$defs/materials" },
    "bias": { "type": "object", "description": "Filled by the C# host (S8): motion, tool change and heat-wait correction factors." },
    "geometry": {
      "type": "object",
      "properties": {
        "clearance": { "$ref": "#/$defs/clearance" }
      }
    }
  },
  "$defs": {
    "source": { "enum": ["config", "firmware_source", "derived", "estimate", "measured"] },
    "materials": {
      "type": "object",
      "description": "Materials of the job (contracts/README.md, 材料, rules A-E). Checked as a whole by tco_set_machine_calibration against the job's input config: any violation is TCO_E_SCHEMA and changes nothing. Unknown fields are violations. A legal value that does not apply is kept out and explained in PRINT_SUMMARY materials_applied.",
      "additionalProperties": false,
      "required": ["materials_version", "family_registry", "registry_version", "entries", "bindings"],
      "properties": {
        "materials_version": { "const": 1 },
        "family_registry": { "const": "tco.material_families/1" },
        "registry_version": { "type": "string", "description": "version of contracts/material_families.json; another version than the native build's is TCO_E_SCHEMA." },
        "entries": { "type": "array", "items": { "$ref": "#/$defs/material_entry" } },
        "bindings": {
          "type": "array",
          "description": "Logical filament (0-based, the T number and the index of tco_job_filament_profile_sha256) to entry. A filament at most once; one entry may serve several filaments. A filament without a binding keeps the native rules.",
          "items": {
            "type": "object",
            "additionalProperties": false,
            "required": ["filament", "material_key"],
            "properties": {
              "filament": { "type": "integer", "minimum": 0 },
              "material_key": { "type": "string", "minLength": 1 }
            }
          }
        }
      }
    },
    "material_entry": {
      "type": "object",
      "additionalProperties": false,
      "required": ["material_key", "profile_identity"],
      "description": "An absent optional field is unknown: the native rule applies. An explicit 0 is the value 0. A preset's idle_temperature = 0 is not a value of this block.",
      "properties": {
        "material_key": { "type": "string", "minLength": 1, "description": "Unique in entries. Never merged with another key, whatever its fingerprint." },
        "profile_identity": {
          "type": "object",
          "additionalProperties": false,
          "required": ["preset_name", "vendor", "effective_profile_sha256"],
          "properties": {
            "preset_name": { "type": "string", "minLength": 1, "description": "Label only, not part of the fingerprint." },
            "vendor": { "type": "string", "description": "Label only, may be empty." },
            "effective_profile_sha256": { "type": "string", "pattern": "^[0-9a-f]{64}$", "description": "tco_job_filament_profile_sha256 of every filament bound to the entry, read from the job's input config; another value is TCO_E_SCHEMA (stale identity)." }
          }
        },
        "family_id": {
          "type": "object",
          "additionalProperties": false,
          "required": ["value", "source", "source_ref"],
          "description": "Omit when unknown. A value that is not a family of the registry version, or contradicts the family of the bound filament's filament_type, is TCO_E_SCHEMA.",
          "properties": { "value": { "type": "string" }, "source": { "$ref": "#/$defs/source" }, "source_ref": { "type": "string", "minLength": 1 } }
        },
        "parked_temperature_c": { "$ref": "#/$defs/sourced_number", "description": "Target of a parked head, C. Above nozzle_temperature_range_high or the filament's lowest print temperature (first and later layers, every variant column) is TCO_E_SCHEMA. Without a range limit: not applied." },
        "hold_threshold_s": { "$ref": "#/$defs/sourced_number", "description": "S1 keeps the head hot through idle gaps (S7 time from the T line that parks it to the one that selects it again) up to max(this, the reheat need)." },
        "drip_observations": { "type": "array", "items": { "$ref": "#/$defs/drip_observation" } }
      }
    },
    "sourced_number": {
      "type": "object",
      "additionalProperties": false,
      "required": ["value", "source", "source_ref"],
      "properties": { "value": { "type": "number", "minimum": 0 }, "source": { "$ref": "#/$defs/source" }, "source_ref": { "type": "string", "minLength": 1 } }
    },
    "drip_observation": {
      "type": "object",
      "additionalProperties": false,
      "required": ["drip_rate_mm3_per_s", "at_temperature_c", "source", "source_ref"],
      "description": "Applies within 5 C of the head's temperature when every stated condition is known for the head and equal; no interpolation. Several apply: source (measured, derived, estimate, config / firmware_source), nearest temperature, most conditions, exact before upper bound, higher rate, array order.",
      "properties": {
        "drip_rate_mm3_per_s": { "type": "number", "minimum": 0, "description": "0 is a known rate, not unknown." },
        "at_temperature_c": { "type": "number", "minimum": 0 },
        "source": { "$ref": "#/$defs/source" },
        "source_ref": { "type": "string", "minLength": 1 },
        "measurement_window_s": { "type": "number", "exclusiveMinimum": 0, "description": "Required with source measured." },
        "upper_bound_only": { "type": "boolean", "description": "The rate is an upper bound and is always used as one." },
        "conditions": {
          "type": "object",
          "additionalProperties": false,
          "description": "Absent: no constraint. The slicer knows nozzle_diameter_mm and nozzle_type of a head; an observation stating any other condition never applies.",
          "properties": {
            "nozzle_diameter_mm": { "type": "number", "exclusiveMinimum": 0 },
            "nozzle_type": { "type": "string", "minLength": 1, "description": "Orca's nozzle_type name, e.g. hardened_steel." },
            "hotend_revision": { "type": "string", "minLength": 1 },
            "ambient_temperature_c": { "type": "number", "minimum": 0 },
            "filament_batch": { "type": "string", "minLength": 1 },
            "dry_state": { "type": "string", "minLength": 1 }
          }
        }
      }
    },
    "clearance": {
      "type": "object",
      "description": "Toolhead clearances of the compacted wipe tower rule (Lix Print.cpp compacted_wipe_tower_clearance). Every field is optional; an absent field keeps the printer config value. A present field can only make the rule stricter: the native side applies max() to radius_mm and dist_to_rod_mm and min() to the three heights, so a looser value is ignored, never an error. Measured values are turned into calibration values by the producer (heights: measured - 2 mm, radii: measured + 2 mm) before they are sent.",
      "additionalProperties": false,
      "properties": {
        "radius_mm":        { "type": "number", "minimum": 0, "description": "Toolhead body radius. Printer config extruder_clearance_radius (U1: 72.5). Tightened by max()." },
        "height_to_rod_mm": { "type": "number", "minimum": 0, "description": "Nozzle tip to the X rod. Printer config extruder_clearance_height_to_rod (U1: 26). Tightened by min()." },
        "dist_to_rod_mm":   { "type": "number", "minimum": 0, "description": "Y distance below which an object passes under the X rod. Printer config extruder_clearance_dist_to_rod (U1: 41.2). Tightened by max()." },
        "height_to_lid_mm": { "type": "number", "minimum": 0, "description": "Nozzle tip to the top of the toolhead. Printer config extruder_clearance_height_to_lid (U1: 140). Tightened by min()." },
        "nozzle_height_mm": { "type": "number", "minimum": 0, "description": "Nozzle tip to the bottom of the toolhead body. Printer config nozzle_height (U1: 2.5). Tightened by min()." },
        "source": { "$ref": "#/$defs/source" }
      }
    }
  }
}
""";
}
