# Revit coverage

What a Revit user can do through the Revit API, and what BIMproxy covers today.

- Date: 2026-12-17. Version 0.4.0. Revit API 2024 to 2027.
- Coverage is measured by capability, not by tool count. A generic tool (`query_elements`, `set_parameters`, `modify_elements`) counts when it really does the job.
- `execute_csharp` (expert mode, off by default, full trust) can reach the whole API. It does not count: a capability is covered only by a tool with the usual checks, confirmations and undo.
- Statuses: **Covered**; **Partial** (only read, or only some kinds or options); **Missing** (the API allows it, no tool does); **Not in the API** (the Revit API cannot do it).
- Score: Covered = 1, Partial = 0.5, Missing = 0. "Not in the API" rows are excluded.
- Each claim was checked against the tool contract or handler, not the tool name.

## Summary

| Domain | Covered | Partial | Missing | Not in the API | Score |
|---|---|---|---|---|---|
| Documents and project setup | 14 | 0 | 0 | 0 | 100 % |
| Selection, query and inspection | 10 | 0 | 0 | 0 | 100 % |
| Modify | 14 | 0 | 0 | 1 | 100 % |
| Architecture | 20 | 0 | 0 | 3 | 100 % |
| Structure | 13 | 3 | 1 | 1 | 85 % |
| Systems (MEP) | 13 | 1 | 0 | 1 | 96 % |
| Rooms, areas and spaces | 10 | 0 | 0 | 0 | 100 % |
| Massing and site | 4 | 0 | 0 | 2 | 100 % |
| Views and graphics | 22 | 1 | 0 | 2 | 98 % |
| Sheets and revisions | 12 | 1 | 0 | 0 | 96 % |
| Annotation and detailing | 15 | 0 | 0 | 1 | 100 % |
| Schedules | 8 | 1 | 0 | 1 | 94 % |
| Families and types | 10 | 1 | 0 | 0 | 95 % |
| Parameters | 6 | 0 | 0 | 0 | 100 % |
| Materials | 7 | 0 | 0 | 1 | 100 % |
| Links, coordinates and import | 8 | 2 | 0 | 1 | 90 % |
| Collaboration (worksharing) | 7 | 0 | 1 | 0 | 88 % |
| Phases, design options, groups | 10 | 0 | 0 | 2 | 100 % |
| Exports | 11 | 0 | 0 | 0 | 100 % |
| Analysis and QA | 8 | 0 | 0 | 1 | 100 % |
| **All** | **222** | **10** | **2** | **17** | **97.0 %** |

Overall: 97.0 % of 234 capabilities the API allows.

## Documents and project setup

| Capability | Status | BIMproxy tools | Gap |
|---|---|---|---|
| Open a project file | Covered | `open_document`, `list_recent_documents` | |
| Open a family file | Covered | `open_document` | |
| New project from a template | Covered | `new_document` | |
| Save, save as | Covered | `save_document` | |
| Backup copy before risky work | Covered | `checkpoint` | |
| Close a document | Covered | `close_document` | |
| Document state and overview | Covered | `get_document_info`, `get_model_overview`, `list_documents` | |
| Project Information | Covered | `set_project_info`, `set_parameters` | |
| Project units | Covered | `manage_units`, `get_document_info` | |
| Undo AI changes | Covered | `undo_action` | |
| Purge unused | Covered | `purge_unused` | |
| Print setup and printing | Covered | `get_view_settings`, `manage_printing`, `manage_view_sets`, `export` | |
| Object styles (model and annotation categories) | Covered | `list_line_styles`, `manage_line_styles` | colour, weights, pattern, material, subcategories |
| Fill patterns | Covered | `list_fill_patterns`, `manage_fill_patterns` | drafting and model patterns |

## Selection, query and inspection

| Capability | Status | BIMproxy tools | Gap |
|---|---|---|---|
| Read and set the UI selection | Covered | `get_selection`, `set_selection` | |
| Saved selections | Covered | `manage_selections` | |
| Find elements by category, class, family, type, level, view, box, parameter | Covered | `query_elements`, `read_chain` | |
| Filter by workset, phase, design option | Covered | `query_elements` | `worksetId`, `phaseId` with `phaseStatus`, `designOptionId` |
| Element identity and parameters | Covered | `get_element`, `get_parameters` | |
| Geometry, location, sketch | Covered | `get_element_geometry`, `get_sketch`, `measure` | |
| Relationships (host, joins, dependents, rooms) | Covered | `get_relationships` | |
| Show elements, open a view | Covered | `show_elements` | |
| Read elements of linked models | Covered | `query_elements`, `get_element`, `get_parameters`, `get_element_geometry` (`linkInstanceId`) | loaded top-level links, read-only |
| Changes since a point in time | Covered | `get_changes_since` | |

## Modify

| Capability | Status | BIMproxy tools | Gap |
|---|---|---|---|
| Move, copy, rotate, mirror | Covered | `modify_elements` | |
| Linear array | Covered | `modify_elements` | |
| Radial array | Covered | `modify_elements` | |
| Align | Covered | `modify_elements` | on an X or Y value or the box of another element; `align_face` puts a face of a wall, floor, roof or ceiling on a reference plane, level or face, locked by default |
| Pin, unpin | Covered | `modify_elements` | |
| Join, unjoin, switch order, cut | Covered | `modify_elements` | |
| Wall join ends (allow, disallow) | Covered | `modify_elements` | |
| Change type | Covered | `modify_elements`, `manage_types` | |
| Delete with impact preview | Covered | `delete_elements`, `preview_change_impact` | |
| Edit a location curve (trim, extend, reshape) | Covered | `modify_elements` | straight walls, beams and lines; no arcs or splines |
| Split walls | Not in the API | | no split method for walls |
| Copy between views or documents (paste aligned, copy from link) | Covered | `modify_elements` | model elements from another open project or a link, view-specific elements between views, legends and drafting views |
| Paint a face | Covered | `assign_material` | |
| Rename, renumber in bulk | Covered | `rename_elements`, `renumber` | |
| Several writes as one atomic action | Covered | `execute_batch` | |

## Architecture

| Capability | Status | BIMproxy tools | Gap |
|---|---|---|---|
| Walls: basic, curtain, stacked | Covered | `create_wall` | |
| Wall properties, attach and detach | Covered | `modify_wall` | |
| Wall profile edit | Covered | `edit_sketch` | |
| Wall sweeps and reveals | Covered | `create_hosted_sweep` | |
| Curtain grids, panels, mullions | Covered | `get_curtain_grid`, `manage_curtain_wall` | |
| Doors and windows | Covered | `place_hosted_instance` | |
| Components, face-based, line-based | Covered | `place_instance`, `create_line_based` | |
| Openings: wall, shaft, by face, vertical | Covered | `create_opening` | |
| Floors (outline, by walls, holes) | Covered | `create_floor` | |
| Ceilings | Covered | `create_ceiling` | |
| Roofs: footprint, extrusion | Covered | `create_roof` | |
| Sketch edit of floors, ceilings, roofs | Covered | `edit_sketch` | |
| Shape editing (slab points, sub-elements, slope arrows) | Covered | `edit_slab_shape`, `create_floor` | points, creases and split lines of floors, roofs and toposolids; slope arrow at floor creation |
| Gutters, fascias, slab edges | Covered | `create_hosted_sweep` | |
| Stairs | Covered | `create_stairs` | straight, L, U, spiral and sketched runs |
| Railings | Covered | `create_railing`, `create_stairs` | along a path of straight lines, or on the sides of stairs without railings |
| Ramps | Not in the API | | no API creates ramps |
| Levels | Covered | `create_level`, `modify_level`, `delete_level`, `list_levels` | |
| Grids | Covered | `create_grid`, `modify_grid`, `list_grids` | multi-segment grids; name, 3D extents, per-view 2D extent and bubbles of an existing grid; move and rotate with `modify_elements` |
| Reference planes | Covered | `create_reference_plane` | |
| Model lines | Covered | `draw_detail` | straight segments only |
| Model text | Not in the API | | no API creates model text |
| In-place families | Not in the API | | no API creates in-place families |

## Structure

| Capability | Status | BIMproxy tools | Gap |
|---|---|---|---|
| Structural columns (points, grid intersections) | Covered | `create_column` | |
| Slanted columns | Covered | `create_column` | `topPoints`; the family must allow slanting |
| Beams (points, along grids) | Covered | `create_beam` | |
| Braces | Covered | `create_beam` | kind `brace` |
| Beam systems | Covered | `create_framing_system` | straight-edged outline, spacing or count |
| Trusses | Covered | `create_framing_system` | needs a truss type of the project |
| Structural walls and floors | Covered | `create_wall`, `create_floor` | |
| Isolated and wall foundations | Covered | `create_foundation` | |
| Rebar sets and stirrups | Covered | `create_rebar`, `list_rebar` | straight bars, rectangular stirrups and any shape of the project's library |
| Area and path reinforcement, fabric | Covered | `create_reinforcement` | no hooks; floors and walls |
| Loads: point, line, area | Partial | `structural_loads`, `list_structural_loads` | not verified in Revit: the test beam gets no analytical member in the Building model |
| Load cases | Covered | `structural_loads` | |
| Load combinations | Covered | `list_structural_loads`, `structural_loads` | create and edit components, type and state; usage not set |
| Analytical model and boundary conditions | Partial | `create_structural_joint` | boundary conditions (Revit 2027 only) and `analytical_properties` (member releases, rotation, section type; role, analyze as, material, panel thickness) with undo; not verified in Revit; enabling the analytical model is a parameter |
| Support check of columns and beams | Covered | `analyze_structural_connections` | |
| Steel connections and fabrication elements | Partial | `create_structural_joint` | generic and loaded connection types; a detailed connection type already in the project is tried and Revit's refusal is kept; not verified in Revit; placing and editing detailed connections needs the Steel Connections add-in API; no fabrication API for structural steel |
| Precast segmentation and shop drawings | Missing | | needs the Structural Precast extension API |
| Run a structural analysis | Not in the API | | no analysis engine in the API |

## Systems (MEP)

| Capability | Status | BIMproxy tools | Gap |
|---|---|---|---|
| Ducts, pipes, trays, conduits, flex (with slope) | Covered | `create_mep_curve` | |
| Fittings and connections | Covered | `connect_mep` | |
| Terminals, fixtures, equipment, devices | Covered | `place_mep_family` | |
| Duct and piping systems | Covered | `set_system_classification`, `list_mep_systems` | |
| Network walk, open ends, connectors | Covered | `analyze_mep_network`, `find_mep_issues`, `get_connectors` | |
| Change sizes | Covered | `set_parameters` | |
| Break a duct or pipe | Covered | `modify_mep` | with or without a union |
| Insulation and lining | Covered | `modify_mep` | |
| Routing preferences | Covered | `list_mep_systems`, `modify_mep` | rules with one size range; other criteria are kept but not edited |
| Electrical circuits | Covered | `manage_electrical`, `list_mep_systems` | create, add or remove elements, connect to a panel, disconnect |
| Wires | Covered | `manage_electrical` | |
| Panel schedules | Covered | `get_panel_schedule`, `manage_electrical` | spare load values are not set |
| HVAC zones | Covered | `modify_mep` | space-based system zones from Revit 2026 |
| Fabrication parts | Partial | `modify_mep`, `list_mep_systems` | convert and place from a service button; hangers and the editing of parts need a fabrication configuration (service, button and part definitions) loaded in the project, which the test models lack, so they are not exposed |
| Automatic sizing and layout generation | Not in the API | | UI tools only |

## Rooms, areas and spaces

| Capability | Status | BIMproxy tools | Gap |
|---|---|---|---|
| Place rooms (point, all closed spaces) | Covered | `create_room`, `create_rooms_in_closed_areas` | |
| Room separators | Covered | `create_room_separator` | |
| Boundaries, area, volume, doors | Covered | `get_room_boundaries` | |
| Finish estimate | Covered | `compute_room_finishes` | |
| Room tags | Covered | `tag_elements` | |
| Room checks | Covered | `qa_check` | |
| Area plans, boundaries, areas, tags | Covered | `list_areas`, `manage_areas` | |
| Spaces | Covered | `list_spaces`, `manage_spaces` | |
| Colour schemes and colour fill legends | Covered | `list_color_fill_schemes`, `manage_color_fill` | numeric entry values in the unit the scheme lists |
| Area and volume computation settings | Covered | `list_areas`, `manage_areas` | the API sets the room boundary location only, not the area one |

## Massing and site

| Capability | Status | BIMproxy tools | Gap |
|---|---|---|---|
| Generic volumes and context (DirectShape) | Covered | `create_direct_shape` | |
| In-place masses | Not in the API | | no API creates in-place families |
| Mass floors, walls and curtain systems by face | Covered | `create_from_mass` | walls and curtain systems on chosen mass faces, mass floors at levels |
| Roofs by face | Not in the API | | no API for roof by face |
| Toposolids: create, points, sub-divide | Covered | `manage_toposolid` | |
| Site components | Covered | `place_instance` | |

## Views and graphics

| Capability | Status | BIMproxy tools | Gap |
|---|---|---|---|
| Floor and ceiling plans | Covered | `create_view` | |
| Structural plans | Covered | `create_view` | |
| Area plans | Covered | `manage_areas` | |
| Elevations | Covered | `create_view` | |
| Sections | Covered | `create_section` | |
| Detail sections | Covered | `create_section` | |
| Callouts | Covered | `create_view_special` | |
| 3D and camera views | Covered | `create_view`, `create_3d_view_with_section_box`, `create_view_special` | |
| Drafting views | Covered | `create_view` | |
| Legends | Partial | `duplicate_view`, `place_legend_component` | no API creates a legend or its first component; a test copies one from a new default-template document, skipped when the template has none: not verified in Revit |
| Duplicate, dependent, rename | Covered | `duplicate_view`, `rename_view`, `rename_elements` | |
| View templates | Covered | `manage_view_templates`, `apply_view_template` | |
| Scale, detail level, style, discipline, phase | Covered | `set_view_properties`, `get_view_settings` | |
| Category visibility and overrides | Covered | `set_view_properties`, `override_graphics` | |
| Element overrides, hide, halftone | Covered | `override_graphics` | |
| View filters | Covered | `list_view_filters`, `create_view_filter`, `apply_view_filter` | |
| View range | Covered | `set_view_range` | |
| Crop region | Covered | `set_crop_region` | |
| Section box | Covered | `set_view_properties` | |
| Workset visibility per view | Covered | `set_view_properties` | |
| Link display settings per view | Covered | `set_view_properties`, `get_view_settings` | custom overrides: detail level only (Revit 2025 or later) |
| Sun and shadow settings | Covered | `set_view_properties`, `get_view_settings` | |
| Scope boxes, matchlines | Not in the API | | no API creates them |
| Rendering, walkthroughs | Not in the API | | no rendering API |
| View images for the AI | Covered | `capture_view`, `capture_elements`, `capture_sheet` | |

## Sheets and revisions

| Capability | Status | BIMproxy tools | Gap |
|---|---|---|---|
| Create sheets with a title block | Covered | `create_sheet` | |
| Placeholder and duplicate sheets | Covered | `manage_sheets` | |
| Place views and schedules | Covered | `place_view_on_sheet` | |
| Viewport and title block type | Covered | `modify_elements` | |
| Align viewports | Covered | `manage_sheets` | |
| Layout review | Covered | `analyze_sheet_layout` | |
| Title block and sheet parameters | Covered | `manage_sheets`, `list_sheets` | |
| Renumber sheets | Covered | `renumber` | |
| Revisions: create, edit, assign | Covered | `list_revisions`, `manage_revisions` | |
| Revision clouds | Covered | `draw_detail` | |
| Revision numbering settings | Covered | `manage_revisions`, `list_revisions` | |
| Sheet and view sets | Covered | `manage_view_sets` | |
| Guide grids | Partial | `manage_sheets`, `modify_elements` | assigned to sheets, copied from another open project; no API creates a guide grid; the copy test is skipped when the default template has none: not verified in Revit |

## Annotation and detailing

| Capability | Status | BIMproxy tools | Gap |
|---|---|---|---|
| Tags by category | Covered | `tag_elements` | |
| Tag options (leader, orientation, material tags) | Covered | `tag_elements` | |
| Text notes | Covered | `create_text_note` | |
| Linear dimensions | Covered | `create_dimension` | |
| Radial and diameter dimensions | Covered | `create_dimension` | Revit 2025 or later |
| Angular and arc length dimensions | Covered | `create_dimension` | arc length: Revit 2025 or later |
| Spot elevations and coordinates | Covered | `create_dimension` | |
| Spot slopes | Not in the API | | no creation method |
| Text and dimension types | Covered | `manage_types`, `set_parameters` | |
| Detail lines | Covered | `draw_detail` | |
| Filled and masking regions | Covered | `draw_detail` | |
| Detail components and annotation symbols | Covered | `place_instance` | no repeating details |
| Keynotes: read, assign, tag | Covered | `list_keynotes`, `set_parameters`, `tag_elements` | |
| Keynote file reload | Covered | `reload_keynotes` | |
| Line styles and line patterns | Covered | `list_line_styles`, `manage_line_styles` | |
| Annotation checks and clean-up | Covered | `find_annotation_gaps`, `clean_annotations` | |

## Schedules

| Capability | Status | BIMproxy tools | Gap |
|---|---|---|---|
| Category schedules | Covered | `create_schedule` | |
| Fields, filters, sort, group, totals | Covered | `edit_schedule`, `get_schedule_definition` | |
| Calculated fields (formulas) | Not in the API | | the API cannot set a formula |
| Read rows | Covered | `get_schedule_data` | |
| Elements behind rows, edit values | Covered | `find_schedule_elements`, `set_parameters` | |
| Key schedules | Covered | `create_schedule` (`kind: key`) | |
| Material takeoff schedules | Covered | `create_schedule` (`kind: materialTakeoff`), `material_takeoff` | |
| Sheet lists, note blocks, revision schedules | Covered | `create_schedule` (`kind`) | revision schedules in a title block family document |
| Appearance and formatting | Partial | `edit_schedule` | column fonts, colours and unit formats; title and heading styles; no borders, merged cells or conditional formats |
| Export to CSV | Covered | `export` | |

## Families and types

| Capability | Status | BIMproxy tools | Gap |
|---|---|---|---|
| List families and types | Covered | `list_families`, `list_types` | |
| Load and reload from a folder | Covered | `list_family_files`, `load_family` | |
| Load selected types from a type catalog | Covered | `load_family` (`types`) | the type catalog .txt next to the file, or the types of the file |
| Duplicate, rename, delete types | Covered | `manage_types` | |
| Replace a type on instances | Covered | `manage_types` | |
| Type parameters | Covered | `set_parameters` | |
| Audit and purge | Covered | `audit_families`, `purge_unused` | |
| Wall, floor, roof, ceiling type layers (thickness, function, material, add, remove, core) | Partial | `list_types`, `manage_types` | sweeps and reveals (`set_sweeps`) and deck profiles are covered; vertical regions are listed and edited by `set_regions` (split, assign a layer, merge); `set_layers` on a type with sweeps not verified in Revit (no sweep profile in the test model); a type with regions refuses `set_layers` |
| Family editor (geometry, reference planes, family parameters, formulas) | Covered | `edit_family` | new family from a .rft template; extrusion, blend, revolution, sweep (solid or void), dimensions, labelled dimensions, locked alignments, types, associations |
| Edit a loaded family and reload it | Covered | `edit_family` (`open`), `load_family` (`familyDocumentId`) | reloading over the family needs `overwrite` and confirm |
| Save a family to .rfa | Covered | `save_document` | `save_as` into an allowed folder with writing; replacing a file needs `overwrite` and confirm |

## Parameters

| Capability | Status | BIMproxy tools | Gap |
|---|---|---|---|
| Read and set instance and type values | Covered | `get_parameters`, `set_parameters` | |
| Bulk edit through a table | Covered | `export`, `apply_parameter_table` | |
| Project parameters: create, bind, rebind, remove | Covered | `manage_project_parameters`, `list_parameter_definitions` | |
| Shared parameter files | Covered | `manage_shared_parameters`, `export` | |
| Global parameters | Covered | `manage_global_parameters` | |
| Required parameters per category | Covered | `get_project_rules`, `qa_check` | |

## Materials

| Capability | Status | BIMproxy tools | Gap |
|---|---|---|---|
| List and read assets | Covered | `list_materials` | |
| Create, duplicate, rename, delete | Covered | `manage_materials` | |
| Graphics and identity | Covered | `manage_materials` | |
| Thermal and structural assets | Covered | `manage_materials` | thermal conductivity, specific heat, density, emissivity, reflectivity, porosity, light; isotropic structural values, created on demand; shared assets are copied with `duplicateAsset`; orthotropic and wood values are edited in Revit |
| Appearance asset | Covered | `manage_materials`, `list_materials` | colour, transparency, glossiness, reflectivity, tint, colour and bump images, any scalar property of the asset schema by name; shared assets are copied first; procedural sub-assets are edited in Revit |
| Assign materials | Covered | `assign_material` | |
| Takeoff | Covered | `material_takeoff` | |
| Material libraries | Not in the API | | no API for libraries |

## Links, coordinates and import

| Capability | Status | BIMproxy tools | Gap |
|---|---|---|---|
| Link Revit models | Covered | `manage_links`, `list_links` | |
| Link or import DWG, DXF | Covered | `manage_links` | |
| Reload, unload, remove links | Covered | `manage_links` | |
| Link IFC | Covered | `manage_links` | writes the `.ifc.rvt` cache next to the file |
| Link or import PDF and images | Covered | `manage_links`, `list_links` | PNG, JPG, BMP, TIF, PDF page, placed in a view |
| Point clouds | Partial | `manage_links`, `list_links` | not verified in Revit (no point cloud can be generated) |
| Import SAT, SKP, 3DM, DGN | Partial | `manage_links` | SAT verified; DGN not verified (Revit refused the plan export in the test); SKP and 3DM not verified (no exporter makes them) |
| Base point, survey point, true north | Covered | `get_coordinates`, `set_coordinates` | |
| Acquire and publish shared coordinates | Covered | `set_coordinates` | |
| Named project locations | Covered | `get_coordinates`, `set_coordinates` | create, rename, set current, delete |
| Copy/Monitor, coordination review | Not in the API | | no API for Copy/Monitor |

## Collaboration (worksharing)

| Capability | Status | BIMproxy tools | Gap |
|---|---|---|---|
| List worksets | Covered | `list_worksets` | |
| Move elements to a workset | Covered | `assign_worksets` | |
| Create, rename worksets | Covered | `manage_worksets` | |
| Element ownership (who borrows what) | Covered | `get_element` | |
| Synchronize, reload latest, relinquish | Covered | `central_model` | relinquish and synchronize behind the setting "Synchronize with central"; synchronize needs the user's approval each time (ADR 0038) |
| Enable worksharing | Covered | `save_document` | mode `enable_worksharing`, saves the central model; behind the setting "Synchronize with central" and the user's approval each time; not undoable; not run in Revit yet |
| Open detached, choose worksets | Covered | `open_document` | `worksets` names the user worksets to open; not run in Revit yet |
| Cloud models | Missing | | the API opens one from project and model ids that BIMproxy has no source for (no cloud project listing for an add-in), and its worksharing cannot be read before opening to refuse an attachment to central; save is the team action `central_model` `synchronize` |

## Phases, design options, groups

| Capability | Status | BIMproxy tools | Gap |
|---|---|---|---|
| List phases | Covered | `list_phases` | |
| Create phases | Not in the API | | no API creates phases |
| Phase created, demolished | Covered | `set_parameters` | |
| View phase and phase filter | Covered | `set_view_properties` | |
| Phase filters: create, edit | Covered | `manage_phase_filters`, `list_phases` | |
| Read design options | Covered | `list_phases`, `query_elements` | |
| Create design options, move elements to an option | Not in the API | | no API |
| Groups: list, create, ungroup | Covered | `manage_groups` | |
| Place group instances | Covered | `manage_groups`, `modify_elements` | place a group type at a point; copies of placed groups |
| Assemblies | Covered | `manage_groups` | |
| Assembly views and sheets | Covered | `manage_groups` | 3D, elevations, sections, schedules and a sheet of an assembly |
| Parts: create, divide | Covered | `manage_parts` | divide with levels, grids, reference planes and horizontal lines |

## Exports

| Capability | Status | BIMproxy tools | Gap |
|---|---|---|---|
| PDF | Covered | `export` | |
| DWG, DXF, DGN | Covered | `export`, `list_export_settings` | |
| DWF | Covered | `export` | |
| IFC | Covered | `export` | version, scope, base quantities, space boundaries, wall splitting, property sets, mapping file, extras; the exporter options passed by name are not in the Revit API reference; not run in Revit yet |
| NWC | Covered | `export` | |
| FBX | Covered | `export` | |
| gbXML | Covered | `export` | |
| Images | Covered | `export` | |
| Schedules, room data, element data (CSV, JSON) | Covered | `export` | |
| SAT | Covered | `export` | 3D views; not run in Revit yet |
| Create or edit export setups | Covered | `manage_export_setups` | DWG/DXF and DGN, common options; layer mapping and DGN seed not covered; not run in Revit yet |

## Analysis and QA

| Capability | Status | BIMproxy tools | Gap |
|---|---|---|---|
| Revit warnings | Covered | `qa_check`, `model_statistics` | |
| Model health statistics | Covered | `model_statistics`, `audit_families` | |
| Clashes inside the model | Covered | `find_clashes` | |
| Clashes with linked models | Covered | `find_clashes` (`linkInstanceId` in `a` or `b`) | |
| Elements in a volume, distances, rays | Covered | `find_elements_in_volume`, `measure` | |
| Duplicates | Covered | `find_duplicates` | |
| Naming and project rules | Covered | `check_naming`, `qa_check`, `get_project_rules` | |
| Energy model settings | Covered | `manage_energy_settings` | analysis type, building type, gbXML export, envelope method, ground level, phase, load options; the conceptual shading, skylight and outside air settings are deprecated in Revit 2027 and not exposed |
| Heating and cooling loads | Not in the API | | no API runs the loads |

## Priorities

The gaps worth most to a BIM manager, by value for effort. Size: S (days), M (one to two weeks), L (more). Done in 0.4: structure, links and imports, documents, modify, annotation and styles, MEP editing, the family editor, central model actions, export options, views, sheets, rooms, materials and analysis.

1. Analytical members in a test model, to prove loads and analytical properties. S.
2. Spot dimension types by `StyleType`, then the survey-based spot elevation test. S.
3. Sweep profiles and a DGN export the tests can use. S.
4. Remaining partial rows: fabrication hangers and part editing (need a fabrication configuration), detailed steel connections (Steel Connections add-in), point clouds, legends and guide grids (no API to create them). M.
