# Kaimo File Server – Design Specification

**Status:** Binding visual and conceptual baseline, aligned with the implemented Web UI as of 2026-09-27
**Scope:** Web UI (`Kaimo_File_Server.Web`) and the Flutter client apps (desktop, iOS, Android)
**Source of truth:** `src/Kaimo_File_Server.Web/wwwroot/css/app.css` (tokens and global primitives) and `src/Kaimo_File_Server.Web/Components/Shared/` (shared components). This document describes them; if the two ever disagree, fix whichever is wrong and keep both in sync.
**Level of detail:** System-level spec, including the shared component contracts (e.g. §10.4 `StatusBadge`).

## 1. Summary for AI systems

Build Kaimo File Server as a focused, robust file-server workbench with strong orientation and visible functions. The interaction model follows the strengths of classic Windows work surfaces — persistent navigation, clear zones, visible commands, lists, tree views, toolbars, detail panels and status indicators — reinterpreted with modern typography, crisp shapes, clean spacing and accessible interaction. It is not a retro skin.

The UI is predominantly neutral, built from several clearly distinguishable neutral layers in both dark and light mode. One accent color — user-selectable, green by default — is used sparingly for primary actions, focus, selection and brand. Shapes are crisp (2–4 px radii). All styling comes from the Kaimo tokens and classes in `app.css` and the shared Blazor components; there is no framework default look anywhere, and Bootstrap is not loaded.

## 2. Normative keywords

- **MUST / MUST NOT:** mandatory.
- **SHOULD:** the default decision; deviations need a documented functional reason.
- **MAY:** allowed option, not the default.

Page specs may extend these rules but must not silently override them.

## 3. Design identity

### 3.1 Intended impression

Kaimo File Server MUST feel like a focused tool that people trust with their data and infrastructure:

- clear, direct and dependable;
- functionally rich without visual clutter;
- technically competent but not cold;
- distinctive and recognizable, but not decorative or playful;
- efficient for enthusiasts and professionals, still readable for less experienced users.

The personality MAY subtly evoke a turtle — calm, robust, long-lived, protected — through stable forms and a calm look, not through a pervasive animal motif.

### 3.2 Modernized Windows principles

- Functions are visible where they are needed.
- Primary commands have text labels or unambiguous, well-known icons.
- Navigation, content, properties and status are recognizable as separate zones.
- Tables/lists, tree views, split panes (list + detail), toolbars and status indicators are first-class components.
- Right-click, hover and keyboard shortcuts speed up work but are never the only way to reach an important function.
- A selection produces visible, contextual commands and information (selection toolbar, detail panel).
- Information density is organized, not blanket-reduced.

Not meant: pixelated retro graphics, heavy 3D bevels, grey 1990s dialogs, imitated OS chrome or a copy of Windows Explorer.

## 4. Core principles

### 4.1 Visible over hidden

- Frequent and important actions MUST be reachable without a context menu, hover reveal or nested overflow menu.
- Context menus SHOULD offer the same commands as a faster secondary path.
- Icon-only buttons are allowed only for universally known commands or tight toolbars and MUST have a tooltip and an accessible name.
- Progress, selection, filters, sorting, permission scope and active synchronizations MUST be communicated visibly (e.g. running-jobs menu, progress toasts, `StatusBadge`).

### 4.2 Progressive disclosure without loss of function

Not everything is shown at once, but the UI MUST signal that more exists. Preferred means: tabs (`<Tabs>`), collapsible sections, detail panels, split views, `InfoButton` explanations and dialogs for focused tasks.

### 4.3 Structure before decoration

Hierarchy comes first from position, spacing, typography, dividers and distinct neutral surfaces; color and shadow are secondary. No hero areas or marketing layouts inside the signed-in application.

### 4.4 Calm density

The default is a balanced-to-compact workbench (base font 14 px, most UI text 12–13 px, list rows ≈ 40 px). Admin create/edit forms MAY opt into the denser `.admin-compact` variant. Avoid large empty cards, oversized headings and needlessly tall controls.

## 5. Color system

### 5.1 Ground rule

At least ~85 % of the perceived surface SHOULD be neutral. The accent is reserved for brand, primary action, active selection, focus and "active/changed" indicators. It MUST NOT be used as a general fill for icons, file types, navigation areas, table rows or headings.

Other colors are allowed only for real semantics: red for danger/error, amber for warning, blue for neutral information, plus the fixed entity and folder colors (5.5). They must not act as competing brand colors.

### 5.2 Theming model

- The theme is set by `data-theme="dark" | "light"` on the root element. **Dark is the default.**
- The accent is set independently by `data-accent` on the same element. Available accents (`ThemeService.Accents`): **green (default)**, magenta, orange, red, blue, yellow, turquoise. Green has no override block; the other accents override only the accent tokens per theme.
- Both values are persisted in `localStorage` (`kaimo_theme`, `kaimo_accent`) and applied by a head script in `App.razor` before first paint. Switching is a pure attribute flip.
- Consequence: code MUST reference accent tokens, never a concrete accent value. Anything built for "green" must also work with every other accent in both themes.

### 5.3 Accent tokens (default green)

| Token | Dark | Light | Use |
|---|---:|---:|---|
| `--color-accent-brand` / `--accent-brand` | `#4AAD0A` | `#3D9400` | logo, brand details |
| `--color-accent-action` / `--accent` | `#3F9E00` | `#338000` | primary buttons, focus ring, active indicators |
| `--color-accent-hover` / `--accent-hover` | `#57BD12` | `#2B6D00` | hover of accent elements |
| `--color-accent-active` | `#338000` | `#235A00` | pressed state |
| `--color-accent-soft` / `--accent-subtle` | `#1D3311` | `#E3F3D1` | active nav item, focus halo, soft selection |
| `--color-accent-border` / `--accent-border` | `#3D7A1E` | `#A3CE7A` | accent edges, active nav border |
| `--accent-strong` | `#6FCE30` | `#235A00` | high-emphasis accent text (selected row name, avatar initials) |
| `--accent-selected` | `#223F13` | `#D5ECBD` | selected list row / card background |
| `--accent-rgb` | `63, 158, 0` | `51, 128, 0` | for `rgba(var(--accent-rgb), a)` |
| `--text-on-accent` | `#0B0E0C` | `#FFFFFF` | text on accent fills (per accent: dark wherever white would fall below 4.5:1 — dark green, orange, blue, yellow, turquoise; light yellow) |
| `--avatar-ring` | `#86EFAC` | `#166534` | profile-picture ring |

Color MUST never be the only carrier of information.

### 5.4 Neutral surfaces

Surfaces differ deliberately in lightness so dark and light mode never look "all the same".

| Semantic token | Legacy alias | Dark | Light | Typical use |
|---|---|---:|---:|---|
| `--color-canvas` | `--bg-primary` | `#151816` | `#E7EAE5` | page background, input fill |
| `--color-surface` | `--bg-secondary` | `#1E221F` | `#FFFFFF` | panels, lists, dialogs, cards |
| `--color-surface-raised` | `--bg-tertiary` | `#272C28` | `#F3F6F1` | sidebar, list headers, secondary buttons, sticky search bar |
| `--color-surface-sunken` | `--bg-sunken` | `#111411` | `#DBDFDA` | recessed areas |
| `--color-surface-hover` | `--bg-hover` | `#303630` | `#E5EAE3` | hover |
| — | `--bg-active` | `#384039` | `#D2D7D1` | pressed / toggle off track |
| `--color-border` | `--border` | `#3B433C` | `#BBC2BA` | default borders, dividers |
| — | `--border-light` | `#465047` | `#CCD1CB` | inner/secondary borders |
| `--color-border-strong` | `--border-strong` | `#59625B` | `#8C948D` | input borders, emphasis |
| `--color-text` | `--text-primary` | `#F0F3F0` | `#1B201C` | primary text |
| `--color-text-strong` | `--text-strong` | `#FFFFFF` | `#0B0E0C` | maximum-contrast text, e.g. `PropertyRow` values |
| `--color-text-secondary` | `--text-secondary` | `#BCC3BD` | `#505852` | secondary text |
| `--color-text-muted` | `--text-tertiary` | `#929B94` | `#5C635D` | metadata, micro-labels, empty states |

Both naming sets are valid; the short legacy aliases (`--bg-*`, `--text-*`, `--border*`, `--accent*`) are what most existing CSS uses and SHOULD be used for consistency. Canvas, sidebar, content surface, list header and dialog MUST stay distinguishable in greyscale; separation must not rely on shadow alone.

### 5.5 Semantic, entity and folder colors

| Token (+ `-subtle`/`-hover`) | Dark | Light | Meaning |
|---|---:|---:|---|
| `--success` / `--success-subtle` | `#4ADE80` | `#15803D` | success, positive state |
| `--warning` / `--warning-subtle` | `#FBBF24` | `#B45309` | warning, attention |
| `--danger` / `--danger-subtle` / `--danger-hover` | `#F87171` | `#DC2626` | error, destructive action |
| `--danger-vivid` | `#FF3B30` | `#F00018` | thin marks on a control only: the "switched off" outline and dot of an unsaved form (§10.3); never text or fills |
| `--warning-vivid` | `#FBBF24` | `#C47F00` | thin marks on a control only: the "changed" outline and dot of an unsaved form (§10.3); never text or fills |
| `--info` | `#7BB7E8` | `#256B9B` | neutral information, progress |
| `--entity-user` / `-soft` | `#77BCE8` | `#236F9F` | users |
| `--entity-group` / `-soft` | `#B59AE7` | `#6F4EAA` | groups |
| `--sync-client` | `#B59AE7` | `#7C3AED` | client-device sync emblem in the file browser (kept apart from the `--info` cloud-sync emblem; saturated in light theme so thin strokes do not read as grey) |
| `--entity-role` / `-soft` | `#E2B769` | `#986313` | roles |
| `--entity-department` / `-soft` | `#E28A84` | `#A3453F` | departments |
| `--entity-pool` / `-soft` | `#6CC7BD` | `#1F7A72` | storage pools and the system backup source (`pool.svg` / `gear.svg`) |
| `--folder-fill` / `--folder-stroke` | amber | amber | folder icons |
| `--change-created` / `-changed` / `-moved` / `-deleted` / `-failed` | aliases | aliases | change types of the sync history and of a backup point's changes (chips, filters): created = `--success`, changed = `--info`, moved = `--entity-group` (violet), deleted = `--danger`, failed = `--warning` (kept apart from the red of a deletion); always paired with an icon (plus, edit, arrow, trash, warning triangle). The matching `FactTile` segment colours are Success / Info / Group / Danger |

Semantic backgrounds are tinted (`*-subtle`); solid fills are reserved for badges, small indicators and important actions. Entity colors identify principal types consistently (picker, chips, tree, lists) and are independent of the chosen accent. Disabled is neutral with `opacity: 0.5` — never faded to illegibility.

## 6. Typography

- **Typeface:** Plus Jakarta Sans (self-hosted variable font, `wwwroot/fonts/`) is the Kaimo typeface. It is used for body text, controls, headings, brand text and micro-labels, exposed as `--font-body` and `--font-heading`. Form controls inherit the page font via the `font: inherit` reset in `base.css`.
- Base: `14px`, `line-height: 1.5`, antialiased.

| Role | Size / weight | Notes |
|---|---|---|
| Micro-label (section, column, group) | 11 px / 600–700, uppercase, `--label-spacing` | `.ui-label`, `.detail-label`, `.file-list-header`; `--text-tertiary` |
| Metadata, hints, badges | 12 px | `.form-hint`, `.detail-panel-subtitle`, `StatusBadge` (11 px) |
| Standard UI text, buttons, rows, nav | 13–13.5 px / 500–600 | `.btn*`, `.file-cell`, `.nav-item` |
| Body, inputs | 14 px | `.edit-input`, `.modal-input` (13 px) |
| Dialog title | 15 px / 600 | `.modal-title` |
| Panel name | 16 px / 700 | `.detail-panel-name` |
| Brand text | 18 px / 680 | sidebar |
| Page title | 22 px / 700, `-0.02em` | `.page-header h1` (18 px below 480 px) |

- Headings are compact and factual, never marketing headlines.
- Paths, hashes, ports, IDs and logs MAY use monospace (`.detail-value--mono`); the font always comes from `--font-mono`, never a literal font stack.
- Weight and size create hierarchy; the accent MUST NOT replace typographic hierarchy.
- File names and primary object names outrank supporting metadata.

## 7. Shape, spacing and depth

### 7.1 Radii — "crisp"

| Token | Value | Applies to |
|---|---:|---|
| `--radius-control` | 2 px | buttons, inputs, selects, chips, badges, nav items, toggles' inner parts |
| `--radius-surface` | 3 px | cards, panels, list wrappers, dropdowns, menus, toasts |
| `--radius-modal` | 4 px | modal dialogs |

- Literal `50%` is allowed only for avatars, status dots and spinners; `999px` only for small round swatches/indicators.
- No other literal radius values. Pill shapes are not used for buttons or badges (`StatusBadge` uses `--radius-control`).
- The whole UI can be switched to square (all three = 0) or "mixed" by changing only these tokens — keep it that way.

### 7.2 Spacing

4 px base scale: `--space-1` 4 · `--space-2` 8 · `--space-3` 12 · `--space-4` 16 · `--space-5` 24 · `--space-6` 32. New CSS SHOULD use these tokens; common literal values in existing CSS follow the same grid (8/12/16/20/24).

### 7.3 Depth

- `--shadow` for lightly lifted elements, `--shadow-lg` for dialogs, context menus, popovers and toasts only.
- Permanently adjacent zones (sidebar, list, detail panel) are separated by surfaces and 1 px borders, not floating shadowed cards.
- A screen MUST NOT dissolve into a collection of identical floating cards. Card grids are acceptable only where the content is genuinely a set of objects (e.g. shares) and then use `--bg-secondary` + `--border` + `--radius-surface`, no shadow.
- Dividers are a deliberate tool: list rows, toolbars, panel headers and action zones use `1px solid var(--border)`.

## 8. Icons and imagery

- Icons are inline SVGs from `wwwroot/svg/` (stroke-based, `currentColor`), so they inherit text color and theme. Nav icons are 18 px; toolbar/row icons 14–18 px.
- Icons are concrete and quickly recognizable; avoid abstract symbols.
- File types have dedicated icons (`file_pdf.svg`, `file_word.svg`, …) with restrained own colors; folders use `--folder-fill` / `--folder-stroke`. They are never recolored with the accent.
- External storage providers (SMB, SFTP, rsync, WebDAV, OneDrive, Google Drive, Dropbox) have their own icons and fixed, theme-independent identification colors (`--provider-*` tokens in `:root`).
- Primary toolbar actions SHOULD combine icon and text; compact secondary actions MAY be icon-only (`.btn-icon`, 34/30 px) with tooltip and `aria-label`.
- The turtle motif MAY appear in logo, onboarding or selected empty states, never as decoration on every view.

## 9. Layout and navigation

### 9.1 Application shell (`MainLayout`)

- **Sidebar** (248 px, `--bg-tertiary`, right border): brand at the top (links to the start page `/`), vertical `nav-item` list — "Overview" first, then categories (`.nav-group`: Storage, Users & access) under uppercase `ui-label` headings; in the 72 px icon rail a 1 px divider replaces the heading — footer on `--bg-secondary` with user avatar/name (links to own profile), logout, theme toggle and accent picker.
- **Active nav item:** `--accent-subtle` background, `--accent-border` border and heavier text — no left-edge accent bar. Hover: `--bg-hover` + border. Never a solid accent block.
- **Main area** (`.main`): scrolls independently and is the only page scroller (it MUST stay `position: relative`, otherwise visually hidden or absolutely positioned content makes the document scroll too), padding `0 32px 24px`. The first child is the sticky global search bar on `--bg-tertiary` (controls share `--topbar-control-h: 40px`, including the scope select and the running-jobs menu).
- **Page header** (`.page-header`): title (`h1`) + `.subtitle` on the left, page actions on the right, 24 px bottom margin.

### 9.2 Work areas

- Information-rich areas use **lists** (header row + `file-row`-style rows) as the default.
- **Admin pattern** (users, groups, roles, departments, shares, connections): `.admin-content` = list on the left, sticky `.admin-detail` panel (≈ 450–460 px) on the right. Selecting a row fills the panel; with no selection it shows `.detail-empty`.
- **Detail view skeleton** (read view of a selected object; MUST be used for new and migrated detail panes), always in this order:
  1. `<DetailHeader>`: icon tile (or `Leading` for an avatar / tinted provider icon, using `.detail-head-icon` and `--round` for avatars), name, subtitle, `StatusBadge`; below it the primary and one or two frequent actions as `.btn-tinted` buttons (accent for the primary, `--info` for run/test actions, `--danger` for cancel), every other action in the "⋯" overflow menu (`<MenuItem>`). Destructive actions are last in that menu, after a separator, and confirm in a `modal-dialog`. Important, frequent functions MUST stay visible buttons (§15).
  2. `.detail-alerts`: one banner per problem or pending state (`.error-banner`, `.warning-banner`, progress), directly under the header; a banner MAY carry its own action.
  3. `.fact-tiles` with 2–4 `<FactTile>`s for the facts that answer "is it OK?" at a glance; optional. One short value per tile: dates use `Compact`; a result (e.g. "last check passed") is shown as the coloured date via `Tone` and spelled out in `Tooltip`, not as value + `Hint`. A tile is not clickable; a link to a related place is a separate arrow button (`OnLink`).
  4. `<DetailSection>`s with `<PropertyRow>`s: each category is a card on `--bg-secondary` with a 2 px `--border` frame: a slightly sunken, full-width title band (2 px `--border` line below it when open) (uppercase label, `--bg-sunken` mixed into the pane) on top, its rows below. Rows alternate with `--bg-hover` (zebra; not `--bg-tertiary`, which is the pane background; in the dark theme the first row is the light one, so the dark band visibly ends) and highlight on hover with `--bg-active`, so a single row clearly belongs to its band and similar rows stay apart; label (60 % `--text-primary` mixed into `--text-secondary`) left / value (`--text-strong`, regular) right on a shared baseline (stacked ≤ 760 px). Every section collapses via its band (native `<details>`; state is not persisted, a reload restores the default); secondary groups (technical IDs) start closed with `InitiallyCollapsed`. Paths, IDs and URLs are `Mono` and `Copyable`. Only a value that names a real object (department, share, connection, repository, pool) is semibold via `Entity`; descriptions, dates, counts and yes/no stay regular. Fact tiles also have a 2 px `--border` frame. A missing value reads `–`. Content that is no label/value pair (a list with its own add/remove actions, a log excerpt, collapsible error lists) goes into the section's `Body`, below its rows.
  - Success of a run/test action is a toast; a failure stays as a banner in `.detail-alerts`.
  - Prefer sections over tabs in a read view; tabs inside a detail pane remain valid only for very large objects, and the read-only content of each tab then follows step 4.
- Scope: the skeleton applies to every **read view** of a selected item, whether or not it has a separate edit view. Panes that mix reading and editing (fields saved in place, e.g. share settings, cloud-access shares, device rename) and editors (notification rules/templates) keep their own layout. Edit forms keep `.workspace-heading`, `.workspace-form`, `.detail-field-grid` and `.detail-actions`.
- Hierarchical data (folders, departments, groups) SHOULD use a real tree view with indentation and expand/collapse state.
- Multi-selection shows the `.selection-toolbar` (count + contextual `.toolbar-btn` actions) above the list.
- Search, filters and sorting MUST show their active state.
- **Selected rows/cards:** `--accent-selected` (or `--accent-subtle`) background, name in `--accent-strong`. No left-edge accent bar/stripe on any selected or active state (rows, cards, tree nodes, vertical tabs, nav items). Never a strong solid accent fill.

### 9.3 Responsive behavior

Responsiveness means prioritization, not shrinking:

| Width | Behavior |
|---|---|
| > 1100 px | full sidebar, list + detail side by side |
| 769–1100 px | sidebar collapses to a 72 px icon rail (labels and user name hidden) |
| ≤ 768 px | sidebar becomes a 60 px top bar; main padding 16 px; list and detail stack; selection toolbar stacks; less important columns (date) hide |
| ≤ 480 px | further columns (size) hide; page title 18 px |

Component-level breakpoints around 620 px are used for dense forms. Important actions stay directly reachable; context menus stay within the viewport. Touch targets grow on small screens without making the desktop view coarse.

### 9.4 Client apps

Web, desktop and mobile share tokens, typography principles, icons, states and brand identity (the Flutter app mirrors these tokens via `ThemeData` + `ThemeExtension`). Navigation and interaction patterns SHOULD adapt to each platform: a desktop toolbar is not copied unchanged onto a phone, and mobile bottom navigation is not forced onto desktop.

## 10. Component inventory

Reuse these before writing anything new. New patterns that will be needed more than once belong in `Components/Shared/` (component + scoped CSS) or, for pure CSS primitives, in `app.css`.

### 10.1 Shared Blazor components (`Components/Shared/`)

| Component | Purpose |
|---|---|
| `Tabs` / `Tab` | All tab strips. Variants: horizontal underline (default), vertical (settings nav), `detail-tabs--panel` (full-bleed bar inside detail panes). Active = accent underline/indicator. Keyboard focus ring is drawn inset (`outline-offset: -2px`) because the strip scrolls and would clip an outside ring. |
| `MultiSelect<T>` | Compact checkbox dropdown for small option sets (e.g. context-menu settings). |
| `PrincipalPickerField` | Single/multi selection of users, groups, roles, departments, shares and storage pools (in the log viewer also syncs, connections, backup jobs and repositories): modal with search, type tabs, scrollable list, selected chips. Always use it for principal and pool selection (`ToPoolItems`; `Disabled` while a save/move runs). |
| `StatusBadge` | Every entity status pill; `Tone` = Positive/Negative/Warning/Neutral. See §10.4. |
| `InfoButton` | Inline "i" button that reveals an explanation (e.g. password rules) instead of static hint walls. Always a hover/focus tooltip (tap pins it on touch); `Text` for a short hint, `ChildContent` + `Title` for rich, non-interactive content in the same look; `Trigger` replaces the icon when the explained element itself should be hovered (a failed status badge that reveals its error). Safe inside `<label>` (trigger is not a labelable element). |
| `BackupDayBar` (backup page, not shared) | Reference for a status history: fixed-height day bars split by outcome (at most one segment per status, problems on top with a minimum height), a mark in every problem segment so colour is never the only carrier, a popover with the single runs on hover, click or Enter (outcome chips on top, then one aligned column per fact, see §10.5). Failed `--danger`, warnings `--warning`, success `--success`, running `--info` pulsing, cancelled a pale mix of `--info` and `--border-strong`, missed a dashed `--warning` outline, no run neutral. |
| `SyncRunStrip` (sync history, not shared) | One bar per run in the same colours and marks, all of one height; a run without changes is neutral. One compact row by default with the facts in a tooltip, unfolded with date and time per bar. The tooltip is plain CSS: `data-tip` on the trigger and a `role="tooltip"` sibling, placed by `popover.ts` without a server round trip. |
| `SyncRoute` (sync history, not shared) | Reference for showing where data goes: a labelled, coloured icon tile per end (what it is, name, folder) and a labelled arrow between them. |
| `DetailHeader` | Header of a detail pane: icon, title, subtitle, `Status`, `Actions` and the "⋯" `MoreActions` menu (§9.2); `IconClass` colours the icon tile (`TileColor.IconClass()`). |
| `MenuItem` | Entry of a dropdown menu (icon, label, `Danger`, `Disabled` + `Tooltip` reason, `Separator`). |
| `FactTile` | Key fact tile (label, value, optional hint, `Tone`, `Compact` for dates, `Tooltip`, optional arrow link) inside `.fact-tiles`. Overview pages only (not detail panes): `Icon` + `IconColor` (category colour) and `Segments` (distribution bar, e.g. healthy / warning / failed / inactive, with a legend of chips so colour is never the only carrier). |
| `ActionTile` | Large quick-access link on overview pages: coloured icon, title, one-line description, arrow. Navigates only; at most one `Primary` (accent surface) per row. |
| `TileColor` | Colour vocabulary for tile icons and segments: categories `Folder` (storage), `User` (people/devices), `Group`, `Role`, `Department`, `Pool` (storage pools, system backup source), `Info` (cloud/sync, backup repositories), `Accent`, `Neutral`, plus `Success`/`Warning`/`Danger` for health segments. Maps to existing tokens via `.tile-icon--*` / `.tile-segment--*`. |
| `DetailSection` | Titled property group, collapsible via its title band (native `<details>`), `InitiallyCollapsed` for secondary groups; `TitleInfo` for an `InfoButton` in the title band (explanations go there, not as hint text in the body); `Body` for free content below the rows. |
| `PropertyRow` | Read-only label/value row; `Mono`, `Copyable`, `Entity` (semibold for object names), "–" for empty values. |
| `SizeInput` | Byte size field: number + unit dropdown (MB, GB, MiB, GiB) and beside them whether the size is valid and how much it is in both unit systems. `Max`, `Required`, `EmptyText` for the meaning of an empty field; block saving with `SizeInput.ProblemOf`. Show stored limits with `FormatHelper.FormatExactSize`. |
| `SaveBanner` | The one save control of a settings form (§10.3 "Save banner"): docked at the bottom of the scrolling pane, slides in only while the form differs from the stored state, Discard + Save, `InvalidText` blocks saving, `ShowOffLegend` explains the red mark, `Warnings` are confirmed in one list at Save. Registers with a cascaded `UnsavedChangesGuard` so the page asks before leaving. Track the stored state with `FormBaseline<T>` (Services/Ui). Bind `OnSave` / `OnDiscard` in the tab itself (not in a wrapper component), so the tab re-renders and its controls show the restored values. |
| `UnsavedMark` | The dot beside the label of a changed value; `Mark` comes from `FormBaseline<T>.Mark(v => v.Field)`: yellow = changed, red = a switch turned off. Also outlines the control in the same field (§10.3). |

### 10.2 Global CSS primitives (`app.css`)

| Area | Classes |
|---|---|
| Buttons | `.btn-primary` (accent fill, one per command group), `.btn-secondary` (neutral, bordered), `.btn-danger`, `.btn-danger-outline` (tinted, fills on hover), `.btn-tinted` (quiet coloured action: tinted surface + toned text; accent by default, `--info`, `--danger`), `.btn-secondary--sm`; all 8×16 px, 13 px; disabled = 50 % opacity + `not-allowed` |
| Icon buttons | `.btn-icon` (34 px, accent hover), `.btn-icon--small` (30 px, neutral hover), `.btn-icon--danger` |
| Toolbars | `.selection-toolbar`, `.toolbar-left`, `.toolbar-count`, `.toolbar-actions`, `.toolbar-btn`, `.toolbar-btn--danger` |
| Forms | `.form-group` (label + control), `.edit-input` (inputs and `select.edit-input` with custom chevron), `.form-hint`, `.toggle-row` + `.toggle-switch`/`.toggle-slider` for booleans, `.toggle-button-group` + `.toggle-btn` (`--active`) for a segmented choice between 2–4 options (`role="radiogroup"`, buttons `role="radio"` + `aria-checked`), a count behind the label in `.toggle-btn-count`, `.choice-list` (fieldset) + `.choice-card` (`--active`, `--disabled`) for a radio choice whose options each need an explanation, styled file picker; checkboxes/radios use `accent-color: var(--accent)`; `.admin-compact` for dense admin forms |
| Focus | Global `:focus-visible` = 2 px accent outline, 2 px offset; text fields add a 3 px `--accent-subtle` halo |
| Lists | `.row-facts` (supporting facts under a row's name, §10.5), `.file-list-header` (micro-label row on `--bg-tertiary`), `.file-row` (10×16 px, bottom border, hover `--bg-hover`), `.file-row--selected` / `.admin-row-selected`; sortable/resizable grid headers: `.col-sortable` + `.sort-arrow--asc|desc` (click cycles descending, ascending, off) and `.col-resize-handle` driven by `columnResize.ts` (file browser, share overview, sync history) |
| Change trees | `.change-tree` + `.change-tree-row` (`--selected`), `.change-tree-head`, `.change-tree-th`, `.change-tree-name` (`--depth`), `.change-tree-toggle` (`--open`), `.change-tree-prefix` / `-label` / `-hint`, `.change-tree-num` (`css/app/change-tree.css`): folding tree of changes with summed `SyncChangeSummary` chips per folder, columns in `--grid-cols`, virtualized rows (sync history delta tree, changes of a backup point); `.change-kind-btn` = change-type filter in a `.toggle-button-group` (icon in its `--change-*` colour, none picked = all, picks are additive) |
| Detail panel | Skeleton: `.detail-head*`, `.detail-alerts`, `.fact-tiles` / `.fact-tile*`, `.detail-section-group`, `.property-list` / `.property-row` (rendered by the components in §10.1). Legacy (edit forms and mixed panes): `.admin-content`, `.admin-list`, `.admin-detail`, `.detail-empty`, `.detail-label`, `.detail-value(--mono)`, `.detail-field-grid`, `.detail-field-value`, `.detail-info` (dashed hint box), `.detail-actions` |
| Create forms | `.create-form-card`, `.create-form-fields`, `.create-form-toggles`, `.create-form-actions` |
| Dialogs | `.modal-backdrop` (45 % black), `.modal-dialog` (`--bg-secondary`, border, `--radius-modal`, 24 px padding, `--shadow-lg`), `.modal-title`, `.modal-text`, `.modal-input`, `.modal-error`, `.modal-warning`, `.modal-actions` (right-aligned, cancel then primary) |
| Menus | `.context-menu` (surface, border, `--shadow-lg`, 4 px padding, 13 px items, danger items tinted red), `.multi-select*` |
| Feedback | `.error-banner`, `.warning-banner`, `.success-banner` (tinted, bordered, 13 px); toasts (`ToastContainer` via `ToastService`: success/error/info/progress with progress bar, bottom-right; the default for save feedback, §10.3); running-jobs menu in the top bar |
| States | `.loading-state` + `.spinner`, skeleton loaders for slow share loads, `.empty-state` / `.empty-hint`, `.detail-empty`, themed Blazor reconnect dialog |
| Settings | stat hero, grouped read-only rows, usage bars |

### 10.3 Behavioral rules

- **Buttons:** at most one visually dominant primary action per local command group. Destructive actions are red, never accent. Every button defines default, hover, focus-visible and disabled; long-running actions show a spinner or progress.
- **Lists:** header, row, hover and selection are distinct states. Row actions MUST NOT appear only on hover. Sorting is shown in the header.
- **Tabs** look like navigation within an area and must not be confused with buttons. The legacy segmented `.admin-tabs` MUST NOT be used for new work — use `<Tabs>`.
- **Read vs. edit:** read-only values render as `<PropertyRow>` (legacy: `.detail-field-value`), never as disabled inputs, so view mode is never confused with edit mode.
- **Dialogs** have a clear title, structured content and a stable action zone. Long settings are split into tabs or sections instead of one huge form. Frequently consulted properties belong in the detail panel; rare, focused tasks may be dialogs.
- **Filter buttons with several choices** (e.g. the change types of the sync history): nothing picked shows everything, the first pick shows only that type, every further pick adds one. A picked button is tinted and framed in its type's colour (`aria-pressed`), an unpicked one is neutral with a coloured icon.
- **Filter in a column header** (reference: direction in `SyncChangeTree`): for a single choice that belongs to one column. A filter icon button behind the label opens a `.context-menu` with `role="menuitemradio"` entries ("All" first); while a filter is set, the button is filled in the accent selection look and names the choice in its `title`/`aria-label`. It must stay reachable when the column shrinks in narrow layouts.
- **Toggles vs. checkboxes:** boolean settings that take effect as a setting use the toggle switch; checkboxes are for selection in lists and permission grids.
- **System states:** loading, empty, error, disabled, permission denied, partial success, read-only demo mode (`demo-banner`) and background activity MUST be designed as their own states. Toasts must not replace persistent information; long uploads, downloads and syncs need visible progress that can be found again (running-jobs menu).
- **Save feedback (default):** the outcome of saving a setting — success **and** failure — is reported as a toast through `ToastService` (`ToastType.Success` / `ToastType.Error`), never as a success or error banner on the page. The toast names what was saved (e.g. "Settings saved: SMB, WebDAV"); a failure says what was not saved, that the user's input is still there, and why, if known. This holds for forms with a Save button and for controls that save at once (e.g. permission grids); a cell that could not be saved returns to its stored value. What stays on the page: validation errors next to the field that causes them (they block saving), and persistent states that outlive the save (e.g. host unreachable, permission denied) as banners. New save paths MUST use this pattern; existing tabs that still show save banners are migrated when touched.
- **Save banner (settings forms):** a settings tab with editable values has no Save button of its own; it saves through `SaveBanner`, placed at the root of the tab so it sticks to the bottom of the scrolling pane. The banner is hidden while nothing differs from the stored state and appears (short slide/fade, no motion with reduced motion) on the first change; it disappears again once the change is saved, discarded or edited back. Controls never save on click (also permission grids such as "Service access"). Changed values are marked yellow (`--warning-vivid`), values that would switch something off red (`--danger-vivid`): a whole box (card, row, matrix cell) gets the `.change-ring--changed` / `.change-ring--off` outline, a single field gets an `UnsavedMark` dot beside its label, which also outlines its control (`.edit-input`, toggle, segmented buttons, picker) when both sit in one field wrapper (`.form-group`, `.settings-row`, `.toggle-row`, …, or `.change-field` for any other wrapper). Every switch that is turned off is red, whatever it controls. The outline lies directly on the control, without a gap. The banner's legend explains the colours: every tab with a switch passes `ShowOffLegend`. Consequences that cut users off (a service switched off, access revoked) are never asked while editing: they are collected and listed in one confirmation when Save is pressed. Leaving the tab or page with unsaved changes asks to stay, discard or save. Actions that act at once (start a backup, send a test mail, delete an item, rename inline) are not part of the form and keep their own buttons.

### 10.4 StatusBadge

`StatusBadge` (`Components/Shared/StatusBadge.razor`, `StatusBadge.razor.css`, `StatusTone.cs`) is the single component for every entity status pill (users, shares, client devices, connections, syncs, …). One pill recipe — border, subtle tinted fill, optional leading dot that inherits the tone color via `currentColor` — with radius `var(--radius-control)`.

| Tone | Meaning | Tokens | Example labels |
|---|---|---|---|
| `Positive` | healthy / affirmative | `--success`, `--success-subtle` | Active, Available, Ready |
| `Negative` | problem / blocking | `--danger`, `--danger-subtle` | Disabled (user), Revoked, Unavailable |
| `Warning` | needs attention, not broken | `--warning`, `--warning-subtle` | Attention required |
| `Neutral` | informational / off | `--border`, `--text-tertiary` | a disabled connection or sync |

The tone drives only the color; the caller always supplies the localized wording from both `.resx` files.

| Parameter | Type | Default | Notes |
|---|---|---|---|
| `Tone` | `StatusTone` | `Neutral` | Semantic color |
| `Label` | `string?` | — | Localized text; ignored when `ChildContent` is set |
| `ShowDot` | `bool` | `true` | `false` for compact boolean-style labels (Yes/No columns) |
| `ChildContent` | `RenderFragment?` | — | Richer content in place of `Label` |
| `Class` | `string?` | — | Extra classes for layout hooks |
| unmatched attributes | — | — | Forwarded to the root `<span>` (e.g. `title`) |

```razor
<StatusBadge Tone="@(user.IsEnabled ? StatusTone.Positive : StatusTone.Negative)"
             Label="@(user.IsEnabled ? Resources.Web_Common_Active : Resources.Web_Common_Disabled)" />
```

For more than two outcomes, compute the tone in code-behind (e.g. a `switch` over the entity state). To position the badge inside a caller's scoped layout, pass a hook class via `Class` and target it through `::deep` from an element the caller owns:

```css
.sync-row ::deep .sync-state { justify-self: start; }
```

### 10.5 Several facts about one object

Duration, size, trigger, owner, date …: facts that stand side by side are separated by **layout**, never by a character. New UI MUST NOT chain visible facts with a middle dot (`·`), bullet, pipe, slash or dash ("4 min 12 s · 1.2 GB · Schedule"): the result reads as one grey sentence, nothing lines up between rows, and a missing value changes the position of all others. Use the first option that fits:

1. **Columns** — the same facts repeat over several rows (lists, popovers, histories): one grid column per fact, shared by all rows (`display: grid` on the list, `grid-template-columns: subgrid` on the rows), `--space-3` or `--space-4` between them. Numbers, durations and sizes are right-aligned with `tabular-nums`. An unknown value keeps its empty cell. On narrow screens the least important column is hidden (§9.3) instead of cutting off every column.
2. **Chips** — counts per status or category: a swatch in the status colour (with its mark, so colour is not the only carrier), the count in `strong`, then the label; `--space-3` between chips, wrapping as whole chips.
3. **Label / value** — facts of a selected object: `<PropertyRow>` or `<FactTile>`, one fact each.
4. **Two lines** — a list row with a name and *one* supporting fact: name on top, the fact below in `small`. A second supporting fact becomes its own column under the name: `<span class="row-facts">` with one `<small>` per fact (fixed vocabulary or dates first, names and addresses last). The second fact starts at the same position in every row and moves below the first when the row is narrow.

Build each fact as its own element; do not `string.Join` facts in C# for display. Where only plain text is possible (`aria-label`, `title`, `<option>`, mails, logs), separate with a comma.

Not a chain of facts, and fine as one text:

- an enumeration of like items uses commas ("Mon, Wed", "7 daily, 4 weekly", host names);
- a kind or label before its value uses a colon ("Backup: Documents", "3 changes not saved yet: SMB");
- a qualifier of a name uses parentheses ("NAS Berlin (SFTP)", "Upload (3)");
- related values that form a phrase are written as one ("Daily at 02:00", "3.4 MB at 1 MB/s").

References: the popover of `BackupDayBar` (chips and columns), the backup activity list (`.row-facts`), the legend of `FactTile` (chips). `FactSeparatorTests` fails the build when a middle dot or bullet appears in shown text or in a `.resx` value.

## 11. Dark and light mode

- Both themes are equal products, not automatic inversions. Dark is the default; the user can switch via the sidebar toggle.
- Each mode has several neutral layers with sufficient contrast (see 5.4).
- Dark mode uses no pure black as dominant background and no pure white for large text; light mode is not "all white" — canvas, sidebar, list headers and inputs are tinted.
- Accents are lighter in dark mode to keep meaning and contrast.
- Every new element MUST be checked in both themes and with at least one non-green accent.

## 12. Motion and interaction

- Transitions are short and direct: 0.1–0.2 s on background, border and color (`120ms ease` in navigation). Panels and toolbars MAY fade in (`fadeIn` 0.15 s). No springy or playful motion.
- Spinners use the shared `spin` keyframes.
- `prefers-reduced-motion: reduce` is honored globally in `app.css` (transitions/animations reduced to ~0); new animations need no extra handling as long as they use CSS transitions/animations.
- Keyboard focus MUST always be clearly visible (global `:focus-visible` outline) and not communicated by color change alone.

## 13. Accessibility

- Target: WCAG 2.2 AA. Text ≥ 4.5:1, large text and essential graphical controls ≥ 3:1 — per theme and per accent.
- All main functions are keyboard-reachable; focus order, accessible names, error messages and live status are semantically correct.
- Color is never the only carrier of selection, success, error, warning or permission (`StatusBadge` combines dot + label; selection adds a 1 px `--accent-border` frame or name weight/`--accent-strong`, plus `aria-pressed` on row buttons, `aria-selected` with `role="option"`, or `aria-current` on non-interactive rows; guarded by `AriaStateAttributeTests`).
- Touch targets SHOULD be ≥ 44 × 44 px on touch layouts; dense desktop controls may be smaller with sufficient spacing and keyboard access.
- Layouts MUST tolerate longer German and English strings without cutting off essential functions. All user-facing text comes from the `.resx` files (both languages).

## 14. Framework policy

- The Web UI is plain Blazor + hand-written CSS: `app.css` (global tokens and primitives) plus scoped `*.razor.css` per component. There is no CSS bundler. `app.css` itself is only an ordered list of `@import`s of the area files in `wwwroot/css/app/` (`tokens.css` first); the import order is the cascade order, so new global rules go into the matching area file, not at the end of `app.css`.
- **Bootstrap is not loaded** (`App.razor` references only `app.css` and the scoped bundle). The files under `wwwroot/lib/bootstrap` are unused leftovers. Bootstrap class names (`card`, `form-control`, `table`, `alert`, `nav-tabs`, `badge`, `row`/`col-*`, …) MUST NOT be relied on for styling; they render unstyled.
- Native controls (`<button>`, `<select>`, `<input>`, checkbox, file input) MUST always carry a Kaimo class or sit inside a styled Kaimo container — a raw browser control is never finished UI.
- Scoped CSS reaches child components' elements via `::deep`. Styles used by more than one page move to `app.css` or a shared component, not copy-paste.

## 15. Anti-patterns

Kaimo File Server MUST NOT:

- tint every interactive or selected surface with the accent;
- render all icons in the accent color;
- hide important functions only behind "…" menus, right-click or hover;
- use large empty areas as a synonym for simplicity;
- consist only of floating cards;
- treat light mode as "all white" and dark mode as "all dark grey";
- create hierarchy by color alone;
- chain facts with separator characters such as `·` or `|` instead of laying them out (§10.5);
- hard-code colors, radii or fonts instead of tokens;
- assume the accent is green;
- imitate consumer-cloud aesthetics, marketing dashboards, or cyberpunk/neon looks;
- copy older Windows UIs pixel by pixel;
- ignore native platform conventions for the sake of artificial sameness.

## 16. Decision order for concrete designs

When page specs or generated designs are ambiguous:

1. Make function and state understandable.
2. Keep important actions visible and reachable.
3. Build hierarchy through layout and neutral layers.
4. Meet accessibility and platform conventions.
5. Reuse an existing component or primitive before creating a new one.
6. Use the accent deliberately for orientation and brand.
7. Add decoration only if it does not weaken the points above.

## 17. Acceptance criteria

A design complies only if every answer is "yes":

- Can the UI be decomposed into navigation, content, commands, details and status without instructions?
- Are frequent main functions visible without discovering a hidden menu?
- Does the UI stay calm and scannable despite visible functions?
- Are dark and light mode each structured by several distinguishable neutral layers?
- Is the accent used sparingly and meaningfully — and does the screen still work with every selectable accent?
- Does the interface remain structurally understandable in greyscale?
- Do lists, toolbars, tree views, panels, dialogs and forms look like parts of one system (shared components and classes)?
- Are important states recognizable without color?
- Are facts that stand side by side separated by layout (columns, chips, label/value), without `·` or `|` between them (§10.5)?
- Does every value come from a token (no hard-coded colors, radii, fonts)?
- Is no element left in a browser or framework default look?
- Are all strings localized in both `.resx` files?
- Does it feel like a modern, robust workbench and not a retro skin?

## 18. Known deviations (audit 2026-09-27)

The implementation largely matches this spec. Undefined tokens, hard-coded fallback colors, literal radii and dark-only border colors found in the audit were fixed on 2026-09-27; the provider colors are now tokens (`--provider-*` in `:root`). The following spots still diverge:

| # | Location | Deviation | Fix |
|---|---|---|---|
| 1 | `UserList.razor` (`.admin-tabs entity-tabs`) | Only remaining use of the old segmented tab control (Users/Groups/Roles switcher), restyled locally. | Optional: migrate to `<Tabs>` if it should look like the other tab strips. |
| 2 | `LogViewer` `.log-exclude-chip`, `ClientDeviceSettings` `.pill`, `MainLayout` `.demo-banner`, `UserList` (2×) | Fully rounded pill shapes (`border-radius: 999px`), which §7.1 reserves for small round indicators. | Optional: `--radius-control`, if they should match the crisp look. |
| 3 | `wwwroot/lib/bootstrap` | 8.4 MB of unused files. | May be deleted. |
| 4 | Notification rule editor (`notif-rule-summary`) | Last user of `.workspace-dl`. All read views (Backup, External Storage, Users/Groups/Roles, Departments, Share links, notification log, Homes) were migrated to the detail view skeleton on 2026-10-13 (`plans/detail-view-layout.md`). | Optional: replace the summary with `PropertyRow`s, then remove `.workspace-dl`. |
| 5 | File browser grid (`FileBrowser.razor`, `.file-row--selected`) | Selected rows are shown visually (background + frame) but expose no selection state to screen readers; the multi-select grid has no ARIA grid roles. | Add `role="grid"`/`row`/`gridcell`/`columnheader` and `aria-selected` on rows, then drop the exemption in `AriaStateAttributeTests`. |

## 19. Reusable master prompt

> Design the requested Kaimo File Server screen according to the Kaimo design spec. Treat Kaimo File Server as a robust, distinctive file-server workbench. Base the interaction logic on the strengths of classic Windows work surfaces: visible commands, clear zones, toolbars, lists, tree views, list + detail panels and explicit status indicators — without a retro look. Use Plus Jakarta Sans as the typeface (uppercase micro-labels for section and column labels), crisp 2–4 px radii, the 4 px spacing scale and accessible interactions. Build the UI mostly from clearly distinguishable neutral layers, using only the tokens from `app.css`. Use the accent (`var(--accent)` and its variants — user-selectable, green by default) sparingly for primary action, focus, selection and brand; never hard-code it or tint the whole UI. Dark and light mode must each have several high-contrast layers. Reuse `Tabs`, `StatusBadge`, `PrincipalPickerField`, `MultiSelect`, `InfoButton` and the global button, form, list, dialog and banner classes before inventing anything new. Important functions must not live only in context, hover or overflow menus. Separate facts by layout (columns, chips, label/value), never with `·` or `|`. Define all relevant interaction and system states, and leave no element in a browser default look.

---

This document defines the shared design language. Page-specific information architecture, content, component assignment and workflows are specified in downstream specs.
