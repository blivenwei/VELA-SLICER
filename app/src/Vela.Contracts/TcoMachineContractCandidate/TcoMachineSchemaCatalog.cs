using System.Text.Json;
namespace Vela.Contracts.TcoMachineContractCandidate;
internal static class TcoMachineSchemaCatalog
{
 internal const string PublisherCoreManifestSha256="ddec95c10de09536148b92c725d3ce76e7d284b621bc19850e3ac5fee2252ba5";
 internal static JsonElement For(Type type)
 { string source = type == typeof(TcoCalibrationDto) ? Calibration : type == typeof(TcoValidationDto) ? Validation : throw new InvalidOperationException("Unknown machine DTO."); using var document=JsonDocument.Parse(source); return document.RootElement.Clone(); }
 private const string Calibration = """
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
        "mesh_probe_point_s": { "type": "number", "minimum": 0 },
        "official_probe_count": { "type": "array", "items": { "type": "integer" }, "minItems": 2, "maxItems": 2 },
        "notes": { "type": "string" },
        "source": { "$ref": "#/$defs/source" }
      }
    },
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
            "soft_speed_mm_s": { "type": "number" }
          }
        },
        "notes": { "type": "string" },
        "source": { "$ref": "#/$defs/source" }
      }
    },
    "materials": { "type": "object", "description": "Filled by the C# host from its presets (S1): idle temperature and hold threshold per material." },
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
 private const string Validation = """
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "$id": "tco.validation/1",
  "title": "U1-TCO G-code validation report",
  "description": "Returned by tco_validate_gcode. pass, failures[].rule/line/message are the frozen core; the remaining fields are additions and may grow.",
  "type": "object",
  "required": ["schema", "validator_version", "rules_version", "pass", "failures"],
  "properties": {
    "schema": { "const": "tco.validation/1" },
    "validator_version": { "type": "integer", "minimum": 1, "description": "Version of the validator's judgement, bumped on every change of a rule's logic or threshold. Bind a verdict to it together with the job, the content SHA-256 and rules_version." },
    "rules_version": { "type": "string", "description": "Version of the device-specific constants the rules use (firmware macros, bed mesh limits, tool change template), e.g. \"u1-firmware/1\"." },
    "pass": { "type": "boolean", "description": "No blocking failure." },
    "failures": { "type": "array", "items": { "$ref": "#/$defs/finding" }, "description": "Blocking findings, at most 20 per rule (failure_count has them all)." },
    "warnings": { "type": "array", "items": { "$ref": "#/$defs/finding" }, "description": "Non-blocking findings, at most 20 per rule." },
    "failure_count": { "type": "integer", "minimum": 0 },
    "warning_count": { "type": "integer", "minimum": 0 },
    "line_count": { "type": "integer", "minimum": 0 },
    "s4_checks": { "type": "boolean", "description": "The file was sliced with S4, so the descent checks of V-A ran." },
    "clearance": {
      "type": "object",
      "description": "Clearances V-A used: the printer config, tightened by the calibration.",
      "properties": {
        "radius_mm": { "type": "number" },
        "height_to_rod_mm": { "type": "number" },
        "dist_to_rod_mm": { "type": "number" },
        "height_to_lid_mm": { "type": "number" },
        "nozzle_height_mm": { "type": "number" },
        "from_calibration": { "type": "boolean", "description": "The calibration supplied at least one clearance field." }
      }
    }
  },
  "$defs": {
    "finding": {
      "type": "object",
      "required": ["rule", "line", "message"],
      "properties": {
        "rule": {
          "enum": ["V-A", "V-B", "V-C", "X-BOUNDS", "X-FLOW", "X-RETRACT", "X-STRUCTURE", "X-OVERLAP", "X-AIR"],
          "description": "V-A: toolhead height and descents (tool change at least 1 mm above the print; with S4, low moves only over the tower and the four clearance tiers). V-B: temperature before extrusion and temperature limits. V-C: bed mesh before extrusion and its range covering every extrusion (files sliced with S9). X-*: additional rules (bounds, volumetric flow, retraction depth, file structure; X-OVERLAP: the wipe tower and an object printed onto each other; X-AIR: a tower extrusion with no printed material below it). New rules may be added; every rule the validator reports is listed here (tco_contract_tests checks the reports against this schema)."
        },
        "line": { "type": "integer", "minimum": 0, "description": "1-based line number; 0 when the finding concerns the whole file." },
        "message": { "type": "string", "description": "Chinese explanation for the user." },
        "fallback_switches": { "type": "array", "items": { "type": "string" }, "description": "Switches whose features can cause this rule to fail." }
      }
    }
  }
}
""";
}
