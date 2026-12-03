# Quixote Semantic UI Contract

This contract is the user-facing boundary for the typed Phase 1 testing scenario and its Playwright adapter. Prefer accessible role, name, state, and keyboard behavior. Use `data-testid` only for repeated or ambiguous surfaces whose role/name is not stable enough on its own. Do not target CSS classes or visual implementation details.

## Golden Journey Surfaces

| Intent | Preferred locator contract | State/assertion |
| --- | --- | --- |
| Open a direct agent chat | `button` named `Open chat with <agent>, <runtime state>` | Agent chat for that ID is visible; runtime state remains available without color |
| Identify an agent row | `agent-row:<agentId>` | Row exists once in the primary sidebar |
| Read agent runtime state | `agent-status:<agentId>` and visible status pill | Accessible name includes `<agent>: <state>` |
| Open Room composer | `room-composer` | Visible in Room |
| Choose Room recipient | `combobox` named `Send to` / `room-target` | `everyone` or stable agent ID |
| Edit a Room message | `textbox` named `Room message` | Focusable, value is editable |
| Send from keyboard | Press `Enter` in `Room message` | One send occurs and the draft clears |
| Insert a line break | Press `Shift+Enter` in `Room message` | Value gains a newline; no send occurs |
| Submit with pointer | `button` named `Send` / `room-send` | Disabled until the draft and an available recipient exist |
| Read an outbound message | `message:user:<messageId>` | `data-message-kind="user"` |
| Read an agent reply | `message:agent:<messageId>:<agentId>` | `data-delivery-state="Completed"` |
| Observe active work | `typing-indicator:<agentId>` | `aria-live="polite"`, `data-delivery-state="active"` |
| Read a failed delivery | `delivery-error:<deliveryId>` with `alert` role | Error text is visible |
| Read a request failure | `global-error` with `alert` role | Dismissible error text is visible |
| Read embedded engine state | `engine-status` | `data-state="available"` or `unavailable` |
| Toggle theme | `button` named `Switch to light theme` / `Switch to dark theme` / `theme-toggle` | `aria-pressed=true` means dark |

IDs are stable engine identifiers, not display names. Tests must not infer behavior from card classes, indentation, colors, or DOM ancestry.

## Keyboard and Accessibility Expectations

- Primary navigation remains usable as buttons and tabs through normal Tab/Shift+Tab order.
- The Room target remains a native combobox; arrow keys and first-letter selection use browser behavior.
- `Room message` receives focus normally. `Enter` sends, `Shift+Enter` inserts a newline, and sending does not move focus unexpectedly.
- The Send button exposes disabled state through native `disabled`, and never relies on color alone.
- Agent runtime status is available as text, not only by dot color.
- Active work is announced once through the typing indicator's polite live region and disappears when delivery becomes terminal.
- Errors use `role="alert"`; non-error engine availability uses visible text plus `data-state`.
- The theme control exposes its current dark-state through `aria-pressed` and has an action-oriented accessible name.
- Reduced-motion behavior removes entrances and pulse transitions without changing layout or control geometry.

## Test Adapter Guidance

Use `getByRole` and accessible names for ordinary controls. Use `getByTestId` only for repeated IDs, retained messages, state surfaces, and artifacts whose accessible name is intentionally variable. The adapter should map scenario actions to these contracts and attach an accessibility-tree snapshot, failure screenshot, Playwright trace, console errors, and network errors to `test-report.json`.

The first golden journey should verify one accessible agent selection, one keyboard send, one terminal delivery, one reply message, typing-state transition, no visible global error, and the engine status. Data test IDs are additive evidence hooks; they do not grant the adapter permission to bypass keyboard or accessibility behavior.
