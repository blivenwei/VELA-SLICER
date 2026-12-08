using System.Text.Json;
namespace Vela.Contracts.TcoTyped;
internal static class TcoPublishedSchemaCatalog {
internal const string CoreManifestSha256="b49f03067769363c71e6d63822dae5f32df27125988d4f7e6934a4a36dd17847";
internal static JsonElement? For(Type type) { string? source=type.Name switch {
"TcoPrintSummaryDto" => """
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "$id": "tco.print_summary/1",
  "title": "U1-TCO print summary",
  "description": "tco_get_json(job, \"PRINT_SUMMARY\") on an exported job. Counts and times come from the U1 time model (S7) run on the exported G-code with the job's calibration; the tower from the Print. Logical tool numbers are taken as physical heads.",
  "type": "object",
  "required": ["schema", "calibration", "total_s", "toolchanges", "last_toolchange_z", "layers", "toolchange_layers", "tools_used",
               "extrusion_bbox", "tower", "tower_time_without_s6_s", "bed_mesh", "features", "materials_applied"],
  "properties": {
    "schema": { "const": "tco.print_summary/1" },
    "calibration": { "type": "string", "description": "Calibration the job used: family, version and speed tier of its firmware block, or \"built-in v0\"." },
    "total_s": { "type": "number", "minimum": 0, "description": "Same as TIME_BREAKDOWN total_s." },
    "toolchanges": { "type": "integer", "minimum": 0, "description": "Tool changes after the start sequence." },
    "last_toolchange_z": { "type": "number", "description": "print_z of the layer of the last tool change after the start sequence; -1 when none." },
    "layers": { "type": "integer", "minimum": 0 },
    "toolchange_layers": { "type": "integer", "minimum": 0, "description": "Layers with at least one tool change." },
    "tools_used": { "type": "array", "items": { "type": "integer", "minimum": 0 }, "description": "Heads selected at any point, ascending." },
    "extrusion_bbox": {
      "description": "Object extrusions, brim included, in G-code coordinates: not the tower, the skirt or the start sequence. null without such extrusions.",
      "oneOf": [
        { "type": "null" },
        {
          "type": "object",
          "required": ["min_x", "min_y", "max_x", "max_y", "max_z"],
          "properties": {
            "min_x": { "type": "number" }, "min_y": { "type": "number" },
            "max_x": { "type": "number" }, "max_y": { "type": "number" }, "max_z": { "type": "number" }
          }
        }
      ]
    },
    "tower": { "$ref": "#/$defs/tower" },
    "tower_time_without_s6_s": {
      "type": ["number", "null"],
      "description": "Time spent on the tower (walls, purges, Z moves inside it), i.e. what the print costs without S6. null when the job has no tower (S6 on, or a single head)."
    },
    "bed_mesh": {
      "type": "object",
      "description": "The start sequence's BED_MESH_CALIBRATE and S9 (u1tco_adaptive_mesh).",
      "required": ["requested", "limited", "probe_points", "s9_off_reason"],
      "properties": {
        "requested": { "type": "boolean" },
        "limited": { "type": "boolean", "description": "The single BED_MESH_CALIBRATE line carries MESH_MIN / MESH_MAX: the mesh covers the printed area only." },
        "probe_points": { "type": ["integer", "null"], "description": "Probe points of that line (PROBE_COUNT x x y); null without PROBE_COUNT or without the line." },
        "s9_off_reason": {
          "enum": ["", "not_requested", "no_mesh_line", "several_mesh_lines", "no_area"],
          "description": "Why the official full-bed mesh was kept. no_area: no extrusions, or none inside the firmware mesh limits."
        }
      }
    },
    "features": {
      "type": "array",
      "description": "u1tco_* switches not at their default.",
      "items": { "type": "object", "required": ["key", "value"], "properties": { "key": { "type": "string" }, "value": { "type": "string" } } }
    },
    "materials_applied": {
      "description": "Receipt of the calibration's materials block: what the job accepted and what took effect. null without a block.",
      "oneOf": [
        { "type": "null" },
        {
          "type": "object",
          "required": ["materials_version", "family_registry", "registry_version", "bindings", "unbound_entries", "unbound_filaments"],
          "properties": {
            "materials_version": { "const": 1 },
            "family_registry": { "const": "tco.material_families/1" },
            "registry_version": { "type": "string" },
            "bindings": { "type": "array", "items": { "$ref": "#/$defs/material_binding" } },
            "unbound_entries": { "type": "array", "items": { "type": "string" }, "description": "Entries no filament is bound to (status unbound): accepted, without effect." },
            "unbound_filaments": { "type": "array", "items": { "type": "integer", "minimum": 0 }, "description": "Filaments without a binding: native rules." }
          }
        }
      ]
    }
  },
  "$defs": {
    "material_binding": {
      "type": "object",
      "required": ["filament", "material_key", "effective_profile_sha256", "extruder"],
      "properties": {
        "filament": { "type": "integer", "minimum": 0 },
        "material_key": { "type": "string" },
        "effective_profile_sha256": { "type": "string", "description": "As checked by tco_set_machine_calibration." },
        "extruder": { "type": ["integer", "null"], "minimum": 1, "description": "The extruder (1-based) the print used for the filament, from the effective filament map after slicing (auto mapping included); compare it with the host's snapshot. null when unknown." },
        "status": { "enum": ["not_applicable"], "description": "Only when the print has no such filament; fields then absent." },
        "reason": { "type": "string" },
        "fields": {
          "type": "object",
          "description": "One entry per optional field the material entry carries.",
          "properties": {
            "family_id": { "$ref": "#/$defs/material_field" },
            "parked_temperature_c": { "$ref": "#/$defs/material_field" },
            "hold_threshold_s": { "$ref": "#/$defs/material_field" },
            "drip_observations": {
              "type": "object",
              "required": ["status", "matched_at_c", "selected"],
              "properties": {
                "status": { "enum": ["no_consumer", "not_applicable"] },
                "reason": { "type": "string" },
                "matched_at_c": { "type": "number", "description": "Temperature the observations were matched at: the head's effective parked temperature." },
                "selected": { "type": ["integer", "null"], "minimum": 0, "description": "Index of the observation rule E selects; null when none applies." },
                "upper_bound_only": { "type": "boolean" }
              }
            }
          }
        }
      }
    },
    "material_field": {
      "type": "object",
      "required": ["status", "requested", "effective"],
      "properties": {
        "status": {
          "enum": ["applied", "not_applicable", "unsupported", "no_consumer", "inactive"],
          "description": "applied: in effect. not_applicable: legal, the conditions do not hold (reason). unsupported: the machine lacks the capability. no_consumer: nothing reads it yet. inactive: the feature that reads it is off."
        },
        "requested": { "description": "The value sent." },
        "effective": { "description": "The value in effect: the request when applied, else the native rule's (null when none)." },
        "reason": { "type": "string" }
      }
    },
    "tower": {
      "type": "object",
      "required": ["mode", "s4_off_reason", "s4_off_message", "skipped_layers", "first_skipped_z"],
      "properties": {
        "mode": {
          "enum": ["none", "every_layer", "change_layers_only"],
          "description": "none: no wipe tower. every_layer: printed on every layer. change_layers_only: S4 in effect, or Lix's wipe_tower_no_sparse_layers."
        },
        "x": { "type": "number", "description": "wipe_tower_x of the plate; absent without a tower." },
        "y": { "type": "number" },
        "width": { "type": "number", "minimum": 0 },
        "depth": { "type": "number", "minimum": 0 },
        "brim_width": { "type": "number", "minimum": 0 },
        "classic_peak_depth_mm": { "type": "number", "minimum": 0, "description": "Depth the classic tower keeps on every layer (set by its busiest layer); absent without a tower." },
        "needed_depth_mm": {
          "description": "Depth the primes of each layer with tool changes take on the tower (the Y span of every tool change's purge extrusions, summed per layer; assumes an unrotated tower): percentiles and mean; null without tower primes. Against classic_peak_depth_mm it shows how much of the tower the busiest layer adds (S14).",
          "oneOf": [
            { "type": "null" },
            { "type": "object", "required": ["p50", "p90", "max", "mean"], "properties": { "p50": { "type": "number" }, "p90": { "type": "number" }, "max": { "type": "number" }, "mean": { "type": "number" } } }
          ]
        },
        "needed_depth_by_layer": { "type": "array", "items": { "type": "array", "items": { "type": "number" } }, "description": "[print_z, depth mm the primes take] per layer with tower primes." },
        "depth_profile": { "type": "array", "items": { "type": "array", "items": { "type": "number" } }, "description": "[z, depth mm] where the classic tower's planned depth changes (WipeTowerData::z_and_depth_pairs)." },
        "s4_off_reason": { "$ref": "#/$defs/s4_off_reason" },
        "s4_off_message": { "type": "string", "description": "Chinese text for the reason; empty when s4_off_reason is empty." },
        "skipped_layers": { "type": "integer", "minimum": 0, "description": "Toolchange-free layers left out of the tower." },
        "first_skipped_z": { "type": "number", "description": "print_z of the first skipped layer; -1 when none." }
      }
    },
    "s4_off_reason": {
      "description": "Why S4 is not in effect. Stable codes (U1TCO::s4_off_reason_code); new codes may be added.",
      "enum": ["", "not_requested", "by_object", "tower_type", "near_tower", "all_layers_needed", "not_faster", "clearance_assertion"]
    }
  }
}
""",
"TcoToolchangeEventsDto" => """
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "$id": "tco.toolchange_events/1",
  "title": "U1-TCO tool change events",
  "description": "tco_get_json(job, \"TOOLCHANGE_EVENTS\"): every T<n> line of the exported G-code that selects another head, start sequence included, in file order. Logical tool numbers are taken as physical heads.",
  "type": "object",
  "required": ["schema", "events"],
  "properties": {
    "schema": { "const": "tco.toolchange_events/1" },
    "events": {
      "type": "array",
      "items": {
        "type": "object",
        "required": ["i", "from", "to", "layer", "in_start", "z", "nozzle_z", "x", "y", "t_model_s", "idle_s", "heater_state", "line", "byte_offset", "purge"],
        "properties": {
          "i": { "type": "integer", "minimum": 1 },
          "from": { "type": "integer", "minimum": 0 },
          "to": { "type": "integer", "minimum": 0 },
          "layer": { "type": "integer", "minimum": 0, "description": "Layers started so far (;LAYER_CHANGE); 0 in the start sequence." },
          "in_start": { "type": "boolean" },
          "z": { "type": "number", "description": "print_z of the layer (;Z: comment); 0 in the start sequence." },
          "nozzle_z": { "type": "number", "description": "G-code Z at the T line, with the tool change template's lift." },
          "x": { "type": "number", "description": "G-code position at the T line." },
          "y": { "type": "number" },
          "t_model_s": { "type": "number", "minimum": 0, "description": "Start of the T line on the S7 time line (same clock as the time table)." },
          "idle_s": { "type": "number", "description": "Time since the new head was parked, on the S7 time line; -1 on its first use." },
          "heater_state": { "enum": ["first", "hold", "standby"], "description": "The new head just before the tool change, from HEATER_PLAN: first use; hold: at print temperature through the whole idle time; standby: cooled down at some point of the idle time, even if preheated back before the tool change. S14 sizes the prime by it." },
          "line": { "type": "integer", "minimum": 1 },
          "byte_offset": { "type": "integer", "minimum": 0, "description": "Of the T line in the G-code file." },
          "purge": {
            "type": "object",
            "required": ["dest", "volume_mm3", "tower_mm3", "ramming_mm3", "dock_mm3"],
            "properties": {
              "dest": { "enum": ["tower", "dock", "infill", "none"], "description": "tower when the tower purge sections extrude, else dock when the head primes at the dock (SM_PRINT_PREEXTRUDE_FILAMENT, S6 or first use), else none. infill is reserved for S5." },
              "volume_mm3": { "type": "number", "minimum": 0, "description": "tower_mm3 + dock_mm3." },
              "tower_mm3": { "type": "number", "minimum": 0, "description": "Filament extruded in the tower for this change: the old head's ramming (; CP TOOLCHANGE UNLOAD) before its T line and the new head's LOAD / WIPE after it." },
              "ramming_mm3": { "type": "number", "minimum": 0, "description": "The old head's ramming, part of tower_mm3 (its material, not the new head's)." },
              "dock_mm3": { "type": "number", "minimum": 0 }
            }
          }
        }
      }
    }
  }
}
""",
"TcoTimeBreakdownDto" => """
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "$id": "tco.time_breakdown/1",
  "title": "U1-TCO print time estimate (S7)",
  "description": "Output of tco_estimate_gcode. Times in seconds. total_s is the sum of the parts. Motion parts include queue restarts and dwells and carry the calibration's motion bias; toolchange_s and heat_wait_s carry theirs. Everything before the first layer change is the start sequence: start_sequence_s comes from the calibration (start_sequence.total_s, with the bed mesh time scaled to the probe count of the file's BED_MESH_CALIBRATE line) when the file has layers; files without layers (bench files) are simulated throughout and report 0. Logical tool numbers are taken as physical heads.",
  "type": "object",
  "required": ["schema", "firmware_family", "total_s", "motion_s", "toolchange_s", "heat_wait_s", "purge_s", "tower_wall_s", "tower_z_s",
               "preextrude_s", "start_sequence_s", "start_sequence_source", "toolchanges", "layers", "planner", "time_table"],
  "properties": {
    "schema": { "const": "tco.time_breakdown/1" },
    "firmware_family": { "enum": ["official", "paxx"], "description": "Planner used, from calibration.kinematics.firmware_family." },
    "total_s": { "type": "number", "minimum": 0 },
    "motion_s": { "type": "number", "minimum": 0, "description": "Moves outside the wipe tower, plus queue restarts and dwells after the start sequence." },
    "toolchange_s": { "type": "number", "minimum": 0, "description": "T commands: calibration.toolchange table (head pair x distance to the old head's dock)." },
    "heat_wait_s": { "type": "number", "minimum": 0, "description": "M109 and TEMPERATURE_WAIT on the simulated heaters (at most max_concurrent_heating heating at once)." },
    "purge_s": { "type": "number", "minimum": 0, "description": "Tower moves in the tool change sections (; CP TOOLCHANGE UNLOAD / LOAD / WIPE)." },
    "tower_wall_s": { "type": "number", "minimum": 0, "description": "Other tower moves: walls and sparse fill." },
    "tower_z_s": { "type": "number", "minimum": 0, "description": "Z-only moves inside the tower (S4 descents and climbs)." },
    "preextrude_s": { "type": "number", "minimum": 0, "description": "SM_PRINT_PREEXTRUDE_FILAMENT after the start sequence (S6 dock primes, first uses)." },
    "start_sequence_s": { "type": "number", "minimum": 0 },
    "start_sequence_source": { "enum": ["calibration", "simulated"] },
    "toolchanges": { "type": "integer", "minimum": 0, "description": "Tool changes after the start sequence (all of them in files without layers)." },
    "layers": { "type": "integer", "minimum": 0, "description": "Layer changes (;LAYER_CHANGE)." },
    "planner": {
      "type": "object",
      "description": "The motion planner alone over the whole file, start sequence included and before the bias: what contracts/tools/klipper_time_reference.py computes with the firmware's toolhead.py.",
      "required": ["motion_s", "restarts", "restart_s", "dwell_s"],
      "properties": {
        "motion_s": { "type": "number", "minimum": 0 },
        "restarts": { "type": "integer", "minimum": 0 },
        "restart_s": { "type": "number", "minimum": 0 },
        "dwell_s": { "type": "number", "minimum": 0 }
      }
    },
    "time_table": {
      "type": "array",
      "description": "[model_time_s, byte_offset of the line, layer, tool changes before it]. Rows: every layer change, tool change and M118 TCO marker; after the start sequence one sampling row as the model time passes every 60 s (at most about 65 s between rows); last, the end row (model_time_s = total_s, byte_offset = file size). In file order, model_time_s never decreasing. model_time_s is when the line at byte_offset starts executing: a tool change row is before the tool change itself. The start sequence is estimated as a whole from the calibration and has no sampling rows; show the printer's macro state there instead of interpolating. model_time_s is on the reported time line. The C# host maps the printer's file position to model time with it (S13) and aligns S8 markers.",
      "items": {
        "type": "array",
        "prefixItems": [
          { "type": "number", "minimum": 0 },
          { "type": "integer", "minimum": 0 },
          { "type": "integer", "minimum": 0 },
          { "type": "integer", "minimum": 0 }
        ],
        "minItems": 4,
        "maxItems": 4
      }
    }
  }
}
""",
"TcoHeaterPlanDto" => """
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "$id": "tco.heater_plan/1",
  "title": "U1-TCO heater plan",
  "description": "tco_get_json(job, \"HEATER_PLAN\"): the heads' temperatures over the S7 time line of the exported G-code, from its M104 / M109 commands and the job calibration's heat model (lag, heat rate, cooling rate, at most max_concurrent_heating heads heating at once). Describes the file as written, with or without S1. Segments of a head are contiguous from 0 to total_s.",
  "type": "object",
  "required": ["schema", "max_concurrent_heating", "heads"],
  "properties": {
    "schema": { "const": "tco.heater_plan/1" },
    "max_concurrent_heating": { "type": "integer", "minimum": 1 },
    "heads": {
      "type": "array",
      "description": "One entry per configured head (nozzle_diameter count, at most 4).",
      "items": {
        "type": "object",
        "required": ["head", "segments"],
        "properties": {
          "head": { "type": "integer", "minimum": 0 },
          "segments": {
            "type": "array",
            "items": {
              "type": "object",
              "required": ["t0", "t1", "state", "target_c"],
              "properties": {
                "t0": { "type": "number", "minimum": 0 },
                "t1": { "type": "number", "minimum": 0 },
                "state": {
                  "enum": ["print", "hold", "idle", "standby", "heating"],
                  "description": "standby: no target. heating: below the target by more than settle_delta. idle: target below the filament's print temperature (cooldown). print: at temperature and selected. hold: at temperature and parked."
                },
                "target_c": { "type": "number" }
              }
            }
          }
        }
      }
    }
  }
}
""",
"TcoPurgePlanDto" => """
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "$id": "tco.purge_plan/1",
  "title": "U1-TCO purge plan",
  "description": "tco_get_json(job, \"PURGE_PLAN\"): where the tool changes of the exported G-code prime the new head and how much, per destination and per tool change (same events as TOOLCHANGE_EVENTS). Grams use the filament's filament_density.",
  "type": "object",
  "required": ["schema", "total_volume_mm3", "total_grams", "by_dest", "s5_shadow", "toolchanges"],
  "properties": {
    "schema": { "const": "tco.purge_plan/1" },
    "total_volume_mm3": { "type": "number", "minimum": 0 },
    "total_grams": { "type": "number", "minimum": 0 },
    "by_dest": {
      "type": "object",
      "required": ["tower", "dock", "infill", "none"],
      "properties": {
        "tower": { "$ref": "#/$defs/total" },
        "dock": { "$ref": "#/$defs/total" },
        "infill": { "$ref": "#/$defs/total" },
        "none": { "$ref": "#/$defs/total" }
      }
    },
    "s5_shadow": {
      "type": "object",
      "description": "N4 shadow analysis: how many tower primes S5 could move into internal sparse infill (nothing is changed). The go/no-go figure of N4 is ratio over at least 20 real models (stop below 0.3).",
      "required": ["tower_primes", "hideable", "ratio", "hideable_volume_mm3"],
      "properties": {
        "tower_primes": { "type": "integer", "minimum": 0 },
        "hideable": { "type": "integer", "minimum": 0 },
        "ratio": { "type": "number", "minimum": 0, "maximum": 1 },
        "hideable_volume_mm3": { "type": "number", "minimum": 0, "description": "Tower prime volume of the hideable tool changes." }
      }
    },
    "toolchanges": {
      "type": "array",
      "items": {
        "type": "object",
        "required": ["i", "from", "to", "dest", "volume_mm3", "grams", "hideable", "not_hideable_reason", "required_mm3", "available_mm3"],
        "properties": {
          "i": { "type": "integer", "minimum": 1 },
          "from": { "type": "integer", "minimum": 0 },
          "to": { "type": "integer", "minimum": 0 },
          "dest": { "enum": ["tower", "dock", "infill", "none"] },
          "volume_mm3": { "type": "number", "minimum": 0 },
          "grams": { "type": "number", "minimum": 0 },
          "hideable": { "type": "boolean", "description": "Shadow analysis: S5 could prime into internal sparse infill instead (internal sparse infill of the layer, same nozzle size, not soluble, not the first layer, not within two layers below solid infill; 1.5 x the prime; tool changes of a layer share its infill in file order). Support is not counted yet." },
          "not_hideable_reason": { "enum": ["", "not_tower", "first_layer", "soluble", "near_top", "insufficient_infill"], "description": "not_tower: nothing primed on the tower. near_top: enough sparse infill, but too much of it within two layers below solid infill." },
          "required_mm3": { "type": "number", "minimum": 0, "description": "1.5 x the tower prime." },
          "available_mm3": { "type": "number", "minimum": 0, "description": "Eligible infill left on the layer when the tool change comes; 0 when not checked." }
        }
      }
    }
  },
  "$defs": {
    "total": {
      "type": "object",
      "required": ["count", "volume_mm3", "grams"],
      "properties": {
        "count": { "type": "integer", "minimum": 0 },
        "volume_mm3": { "type": "number", "minimum": 0 },
        "grams": { "type": "number", "minimum": 0 }
      }
    }
  }
}
""",
"TcoRegionExposureDto" => """
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "$id": "tco.region_exposure/1",
  "title": "U1-TCO color region exposure",
  "description": "tco_get_json(job, \"REGION_EXPOSURE\"): color regions of the sliced objects, for S12. A region is an unbroken run of layers of one object whose slices have the same outer wall filament. Values are for one instance.",
  "type": "object",
  "required": ["schema", "regions"],
  "properties": {
    "schema": { "const": "tco.region_exposure/1" },
    "regions": {
      "type": "array",
      "items": {
        "type": "object",
        "required": ["region_id", "tool", "object", "instances", "z_min", "z_max", "volume_mm3", "exposed_side_mm2"],
        "properties": {
          "region_id": { "type": "integer", "minimum": 1 },
          "tool": { "type": "integer", "minimum": 0, "description": "Outer wall filament, 0-based (T number)." },
          "object": { "type": "string" },
          "instances": { "type": "integer", "minimum": 1 },
          "z_min": { "type": "number", "description": "Bottom of the region's first layer, object coordinates." },
          "z_max": { "type": "number", "description": "print_z of its last layer." },
          "volume_mm3": { "type": "number", "minimum": 0, "description": "Slice area x layer height." },
          "exposed_side_mm2": { "type": "number", "minimum": 0, "description": "Length of the region outline on the object's outline (not against another color) x layer height: the visible side walls. Top and bottom faces are not included." }
        }
      }
    }
  }
}
""",
_ => null }; if(source is null)return null; using var document=JsonDocument.Parse(source); return document.RootElement.Clone(); } }
