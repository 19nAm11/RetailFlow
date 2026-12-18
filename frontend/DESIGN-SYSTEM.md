# RetailFlow design system

The dashboard at `/` is a working example of the system. It uses sample operations data, with a period selector, order search and status filtering, and a CSV export of the filtered rows.

## Foundations

Use the CSS variables in [tokens.css](src/shared/styles/tokens.css) in new screens. Use feature CSS Modules for composition and shared primitives for recurring controls.

| Foundation         | Convention                                                                                                                                                                                                                                                           |
| ------------------ | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Typography         | System sans-serif stack with Inter when installed. Use 12 px for supporting data, 14 px for controls and table cells, 18 px for section headings, and a fluid 28–34 px page title at the default browser font size. Use tabular numerals for columns and KPI totals. |
| Spacing            | Start from a 4 px unit. Use 8–12 px inside controls, 16–24 px for panel padding and gaps, and 24–40 px between larger groups.                                                                                                                                        |
| Surfaces and color | Use the light canvas behind white panels, dark ink for primary text, softer ink for supporting text, and purple for primary actions and active navigation. Use semantic foreground and background pairs for status. Give every status a visible text label.          |
| Interaction        | Use the shared focus outline and keep controls at least 44 px tall at the default browser font size. Use native button disabled state and keep the current section marked with `aria-current`.                                                                       |

## Components

| Primitive                     | Use                                                                                                                                                                                           |
| ----------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Button`                      | Primary for the main action, secondary for alternatives, and ghost for low-emphasis actions. Supply an accessible name for icon-only controls.                                                |
| `TextInput` and `SelectField` | Supply a label even when it is visually hidden. Pass an error to `TextInput` to associate its message with the input.                                                                         |
| `DataTable`                   | Supply a caption, column headers with `scope="col"`, and row headers where useful. Its labeled scroll region keeps the table usable on narrow screens.                                        |
| `Badge`                       | Use text with the relevant semantic tone for compact status.                                                                                                                                  |
| `Dialog` and `DialogClose`    | Use a descriptive title, optional explanatory text, and a named trigger. Radix manages focus containment, Escape, and focus return. The same primitive supports the mobile navigation drawer. |
| `Notice` and `FeedbackRegion` | Use a notice for inline feedback or an empty state. Keep the feedback region mounted to announce success politely and errors assertively.                                                     |

Use native elements for inputs, selects, and tables. Radix Dialog covers modal behavior and Lucide supplies individual icons. [Radix Dialog](https://www.radix-ui.com/primitives/docs/components/dialog) · [Lucide React](https://lucide.dev/guide/react)

## Responsive behavior

The desktop shell uses a sidebar and a four-column KPI grid on wider viewports. The grid becomes two columns on smaller screens. At 58 rem and below, the sidebar moves into a modal drawer. At 44 rem and below, the charts stack vertically. The orders table scrolls within its own labeled region, preserving the column labels and leaving the page width intact. The sales figure has a text equivalent and order status values appear in a labeled legend.

Run `npm run test:e2e` to check the dashboard at 1440 px, 768 px, and 375 px. The browser suite also checks dialog focus return, order filters, and CSV export.
