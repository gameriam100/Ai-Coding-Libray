# VoxelForge GUI Style Rules

These standards apply to every editor screen and new control.

## Visual system

- Current native GUI baseline: VoxelForge 1.5.56. Preserve the original HTML editor interaction model when native controls are revised; do not redesign selection workflows independently.
- Keep the main menu 1.25× the former 478-pixel width (598 pixels) unless a smaller responsive layout is required.
- Use rounded-square controls: 8-pixel button corners, 10-pixel cards, and 14-pixel outer menu corners.
- Use distinct, intuitive, colored symbols for navigation and common actions; every icon-only control must retain a tooltip and accessible action name.
- Do not compress labels to fit. Wrap them or allocate more width.

- Typeface: Segoe UI for interface text; Consolas only for coordinates and numeric values.
- Primary text: `#172033`; normal text: `#334155`; secondary labels: `#64748B`; metadata: `#94A3B8`.
- Canvas: `#EEF2F7`; panel: `#FFFFFF`; section surface: `#F7F9FC`; border: `#DBE3EC`.
- Primary action: `#2563EB`; selection: `#1D4ED8`; success: `#047857`; warning: `#B45309`; danger: `#B91C1C`; cyan: `#0E7490`.
- Prefer light surfaces, subtle one-pixel borders, and restrained shadows.

## Spacing and controls

- Use a 4-pixel spacing unit. Standard gaps are 4, 8, 12, and 16 pixels.
- Cards use 8-pixel internal padding and 7-pixel bottom spacing.
- Labels use 11-pixel semibold text; body text uses 11–12 pixels.
- Supporting text is 9–10 pixels and should be short.
- Buttons are at least 28 pixels tall, with 7-pixel corners and 8-by-5 pixel padding.
- Combo boxes are at least 30 pixels tall; text boxes are at least 29 pixels tall.
- Keep text readable: wrap long labels or widen the panel instead of compressing text.

## Navigation and icons

- Use recognizable, colorful icons for primary tabs and common actions.
- Every icon-only control has a tooltip and an accessible action name.
- Keep icon sizes and alignment consistent.
- Undo, redo, pin, visibility, clear, view, save, and export actions each have distinct icons.

## Interaction rules

- Selected navigation uses a pale blue surface, blue border, and blue foreground.
- Hover and pressed states must remain visible; disabled controls must be clearly muted.
- Unpinned viewport clicks enter first-person mode and close the menu.
- Pinned mode keeps the menu open while viewport editing remains available.
- Selection uses right-click Pos 1 followed by right-click Pos 2. The next pair starts with a new Pos 1.
- The Selection page shows concise position and volume progress, not a paragraph describing each action.
- Do not show explanatory filler such as “Fills every block position inside the selected volume.” Keep operation labels and controls concise.

## Layout

- The navigation rail remains fixed-width; content remains wide enough for full labels.
- Viewport coordinates hide whenever the menu is open.
- Settings are grouped into short collapsible sections.
- Diagnostic instructions and internal status strings do not appear in normal settings UI.
