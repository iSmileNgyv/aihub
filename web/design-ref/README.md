# Design reference (source of truth for the UI)

Interactive prototype exported from the design canvas (https://claude.ai/artifact/UPMeSQQXf2zxeJPjqZmftj).
Each file is one screen in "Design Component" format: HTML markup inside `<x-dc>`, page CSS in `<helmet><style>`,
and a `class Component` script whose `renderVals()` holds the sample data and the interaction logic.
`{{ name }}` = value from `renderVals()`, `<sc-if>` = conditional, `<sc-for>` = loop. Read it as a spec:
copy layout, spacing, colours and behaviour; do not copy the template syntax.

| File | Screen → route |
|---|---|
| `Home.dc.html` | Home (after login) → `/` |
| `Main.dc.html` | Code → Projects / Servers tabs + "Add project" 3-step dialog → `/code` |
| `Workspace.dc.html` | Code workspace of one project → `/code/[projectId]`. Modes on the left rail: Build, Code, Source, Tests, Server, Deploy, Tasks, Settings; AI panel on the right; bottom panel (terminal/logs/problems) |

Design tokens used everywhere (dark only for now):
background `#0B0C0E`, raised `#0D0E10` / `#0F1012`, card `#111214`, control `#16181B`, border `#1C1E22` / `#22252A` / `#2A2D33`,
text `#E6E7EA`, muted `#9298A3`, dim `#7F858F`, accent `#5B6CFF` (hover `#6E7DFF`, soft text `#C3CDFF`, soft bg `#1E2233`, soft border `#343A66`),
success `#3FB68B`, warning `#E5A54B`, danger `#F0616D`. Fonts: Inter, JetBrains Mono. Radius 6–12 px. Icons: thin stroke SVG.
Texts in the prototype are English placeholders — real UI strings go through i18n (az is the source language).
Values like `[YOUR-DOMAIN]`, `[LIMIT]` are unknown on purpose.
