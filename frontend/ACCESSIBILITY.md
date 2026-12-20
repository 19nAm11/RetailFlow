# RetailFlow frontend accessibility

## Audit scope

The audit uses the React application’s existing routes and test fixtures. It covers viewport reflow, keyboard operation and focus, control names and descriptions, contrast, dialogs, semantic tables, and live feedback. The assessment uses selected WCAG 2.2 Level A and AA criteria. [WCAG 2.2](https://www.w3.org/TR/WCAG22/)

## Findings and fixes

| Area               | Verified finding                                                                                                                                        | Improvement                                                                                                                                                                                                                          |
| ------------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| User menu          | Axe reported an accessible-name mismatch on the repeated user-menu control at mobile and desktop widths.                                                | Decorative user icon and the existing meaningful menu name replace the conflicting initials.                                                                                                                                         |
| Form controls      | The old control border achieved 2.05:1 against white and 1.93:1 against the canvas.                                                                     | The revised boundary achieves 3.68:1 against white and 3.47:1 against the canvas. The shared visible focus outline also exceeds 3:1 on the tested surfaces.                                                                          |
| Mobile order entry | The populated cart with validation errors expanded a 320px viewport to 394px.                                                                           | Shrinkable grid tracks contain the cart and its horizontal table scrolling.                                                                                                                                                          |
| Mobile analytics   | Expanded chart tables and a large exact monetary value expanded a 320px viewport to 795px.                                                              | Shrinkable tracks, wrapping metric values and freshness text, and scoped table scroll regions preserve access to all text and values.                                                                                                |
| Tables             | Scroll wrappers were always keyboard tab stops, even when all columns fit.                                                                              | A resize-aware wrapper adds a named, described keyboard scroll region and visible instructions when columns overflow. Tables retain their captions and column and row headers. The inventory projection now uses the same component. |
| Forms              | Textarea hint attributes were replaced by error attributes. The order form could focus an offscreen error summary or lose focus after removing an item. | Preserve both textarea descriptions and invalid state, reveal the error summary on focus, announce removed items, and restore focus to the order items heading or the store field when starting another order.                       |
| Notifications      | A success toast could disappear while its dismissal button had keyboard focus.                                                                          | Timers pause during focus or pointer interaction and resume when interaction ends. Explicit dismissal moves focus to an adjacent notification or the previous control.                                                               |
| Charts             | The sample sales comparison depended on hover or a visually hidden list for individual values. Some chart marks were light against white.               | A keyboard-operable disclosure exposes exact chart values in a table, and chart colors and the previous-period pattern distinguish the series. Live analytics retains its labeled graphics and exact-data tables.                    |

The non-text contrast threshold is 3:1 for required UI boundaries and graphics. Wide data tables can scroll within their containers at narrow viewports. [Contrast criterion](https://www.w3.org/WAI/WCAG22/Understanding/non-text-contrast.html) · [Reflow criterion](https://www.w3.org/WAI/WCAG22/Understanding/reflow.html)

## Checkpoint I+ review

Four Chromium assertions reproduced missing keyboard or navigation affordances before the fixes. The registration heading now retains the shared focus outline when arriving from a keyboard CTA. Signing in or receiving approval focuses the first workspace heading when no other control has focus. Demo pagination transfers focus to the remaining enabled button at either boundary. The signed-out page also offers a direct Return home link.

- Public coverage includes Home, Features, Architecture, Register and all six demo pages. The public suite checks reflow at 320, 768 and 1440 CSS pixels and runs Axe at both ends of that range. Additional local HTTPS checks included sign-in, sign-out and 404 pages. Each checked page had one main landmark and one first-level heading.
- The auth suite checks protected pages and details, including form validation, conflict recovery, pending and missing-store messages, sign-out, and Settings. It exercises responsive dialogs, empty results, loading, failure and retry. The separate six-page sample scan does not establish coverage of every live data combination.
- Demo and staff tables use labeled scroll regions when needed. Keyboard tests cover pagination, drawer and dialog dismissal, store changes and order details. Exact sales figures are available through a disclosure and table. The stock summary exposes text counts alongside the ring chart.

## Verification

Run from `frontend/`.

```powershell
npm run check
npm run build
npm run test:e2e
```

- `e2e/accessibility.spec.ts` exercises six workspace routes at 320, 375, 768, and 1440 CSS pixels. Axe scans every route at 375 and 1440 pixels using the WCAG A/AA tags in the test.
- The same suite checks keyboard scrolling, focus containment and Escape in the navigation dialog, resizing a table, caption and header semantics, and the computed contrast of focus and input borders.
- Authenticated browser fixtures exercise mobile sign-in, store validation, product creation, inventory adjustments, populated order entry, order details and confirmation dialogs, and analytics with expanded data tables.
- Component tests verify linked textarea messages and notification focus/timing. Existing browser tests cover the skip link, responsive navigation, menu keys, route focus, modal dismissal and validation focus.

The final audit run passed the production build, lint, formatting and TypeScript checks, all 109 unit and component tests, and all 54 Chromium browser tests. The dedicated axe scans found no violations using the selected tags on the tested views. The real local Keycloak/API smoke test also passed login, all six protected workspace pages, store access checks, and logout.

The automated checks examine the browser DOM and accessibility semantics. Physical devices, assistive-technology speech output with NVDA/VoiceOver, and third-party identity provider screens require separate manual evaluation. These results do not constitute WCAG certification.
