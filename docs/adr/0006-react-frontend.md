# ADR 0006 — React, TypeScript, and Vite for the staff UI

**Status** — Accepted for v1.0 design

## Context

Staff need an interactive multi-line cart, store switching, inventory and order views, and actionable feedback when an order is rejected or expires. The browser also needs to preserve a create key across a transport retry. The backend owns permissions and committed business outcomes.

## Decision

Build the staff UI with React and TypeScript, using Vite for local development and the production build. Serve the built UI and proxy API requests through the same public HTTPS origin. Keep cart and display state in the browser. Use the API's response to reconcile inventory and order state, and reuse the same create key when retrying the same submission. Treat server validation and permissions as authoritative. Cover the main staff and role-restricted workflows with Playwright.

## Alternatives

| Option | Assessment |
| --- | --- |
| ASP.NET Core Razor Pages or MVC | Keeps rendering and deployment closer to the .NET backend. The interactive cart and recovery from interrupted submissions would still need deliberate browser-side state and behavior. |
| Blazor | Keeps more frontend work in C#. It changes the rendering and deployment model and would require validating reconnect and client runtime behavior for the chosen hosting mode. |
| Vue or Svelte with TypeScript | Can support the same workflows against the same API. No current requirement favors a different framework over the agreed React toolchain. |

## Consequences and tradeoffs

The API contract can be tested separately from the UI and the frontend can evolve its interaction flows independently. Maintaining a TypeScript toolchain and the .NET solution adds build and dependency maintenance. The browser can render stale data, so it must handle conflicts and refresh at deliberate points. Frontend route guards and hidden buttons improve navigation. The API still enforces authorization on every request.

## Revisit when

- Measured browser performance or accessibility issues persist after simplifying state and rendering, and a prototype demonstrates a better outcome under the same workflows.
- The product shifts toward mostly server-rendered pages or requires capabilities the current client architecture cannot meet within its deployment constraints. Preserve the API and authorization contracts through any migration.

See the [React responsibilities](../architecture.md#runtime-topology) and [staff workflows](../user-stories.md).
