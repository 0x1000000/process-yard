# Debug UI HTTP interface

Build ProcessYard with the Debug configuration. Create a dedicated test profile directory, put an empty
`.processyard-debug-profile` marker in it, and write a synthetic `managed-apps.json`. Use the profile's default catalog
path. Set these variables only for the process you launch:

| Variable                      | Value                                                            |
|-------------------------------|------------------------------------------------------------------|
| `DOTNET_PROCESSYARD_UI_DEBUG` | `1`                                                              |
| `PROCESSYARD_DEBUG_PROFILE`   | Absolute path to the marked test profile                         |
| `PROCESSYARD_DEBUG_UI_TOKEN`  | A separate random 32-byte token encoded as 64 hexadecimal digits |

Read the assigned loopback URL from `debug-ui.url` in that profile. Send `Authorization: Bearer <debug token>` on every
request.

| Request                       | Result                                                      |
|-------------------------------|-------------------------------------------------------------|
| `GET /windows`                | Visible ProcessYard windows and their IDs and logical sizes |
| `GET /tree?window=<id>`       | Element labels, IDs, bounds, and enabled states             |
| `GET /screenshot?window=<id>` | PNG of the window's Avalonia content                        |
| `POST /actions`               | JSON action with `id` and `operation`                       |

While a workspace prompt is open, the tree lists the prompt controls. Read the tree again after dismissing it to access the page controls.

Actions include `invoke`, `toggle`, `focus`, `edit` (with `text`), `open` and `close` (for dropdowns),
`select` (with a zero-based `index`), and `scroll`
(with logical `x` and `y` offsets). Read the tree again after each action. The tree omits text-field values and the
bridge does not edit password fields. Use synthetic data for screenshots, which show the rendered content.

The production MCP endpoint uses its own settings and token. Release builds exclude the debug listener and its protocol
types.
