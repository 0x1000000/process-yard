# ProcessYard screenshots

These screenshots follow a demo catalog through setup, API readiness, live output, and a React rebuild. The captures use ProcessYard's Dark theme, a wider catalog pane, and synthetic storefront data.

## Live watch mode

Storefront, Fulfillment, and Operations are expanded. Storefront Frontend shows its webpack watch console alongside the running services.

[![Three active project groups and the Storefront Frontend watch console](processyard-watch-mode.png)](processyard-watch-mode.png)

## 1. Catalog overview

Storefront, Fulfillment, and Operations are top-level groups. Their counters summarize the state of the five demo processes.

[![Catalog overview](01-catalog.png)](01-catalog.png)

## 2. Storefront stack

The expanded catalog shows the frontend watcher and the Backend subgroup, with Catalog API and Checkout API nested inside.

[![Storefront stack](02-storefront.png)](02-storefront.png)

## 3. Shared preparation

The Storefront group runs a PowerShell preparation step to load demo configuration before starting its processes.

[![Shared preparation](03-group-preparation.png)](03-group-preparation.png)

## 4. Waiting for API readiness

Catalog API prints `Waiting for readiness keyword: Listening on` while it loads its fixtures. ProcessYard shows **Awaiting startup keyword** until the API prints `Listening on` to stdout.

[![Waiting for API readiness](04-api-starting.png)](04-api-starting.png)

## 5. Live API console

The readiness message and successful health check are visible in the running API's console.

[![Live API console](05-api-console.png)](05-api-console.png)

## 6. Running Storefront stack

The Storefront group view shows its running processes and provides controls for starting, stopping, and restarting the stack.

[![Running Storefront stack](06-storefront-running.png)](06-storefront-running.png)

## 7. Watcher waiting for an edit

Webpack has compiled the React frontend and is watching `src/` for edits.

[![Watcher waiting for an edit](07-watch-idle.png)](07-watch-idle.png)

## 8. React compile error

The console shows webpack's error for a missing `./ProductCard` import in `src/App.jsx`. ProcessYard reports **Waiting after failure** because the watcher stays active. A connected coding agent can read the same stderr diagnostic with the MCP tool `get_step_output` for the frontend's launch step.

[![Storefront Frontend console showing the missing ProductCard compilation error](10-watch-error.png)](10-watch-error.png)

## 9. Successful rebuild

Fixing the React import triggers another build. ProcessYard returns the watcher to **Waiting after success**.

[![Successful rebuild](11-watch-recovered.png)](11-watch-recovered.png)

## 10. Continuous processing configuration

The frontend launch editor shows the output markers that ProcessYard uses to track compilation, successful builds, and errors.

[![Continuous processing configuration](12-watch-configuration.png)](12-watch-configuration.png)

## 11. Watched order log

The Fulfillment order worker’s log records an order, inventory reservation, and shipment as the worker processes synthetic data.

[![Watched order log](13-worker-log.png)](13-worker-log.png)

## 12. Operations stack

The Operations group shows the running Reporting API and the group controls.

[![Operations stack](14-operations.png)](14-operations.png)

## 13. Dark appearance

The appearance settings show the selected Dark theme used throughout the gallery.

[![Dark appearance](15-dark-settings.png)](15-dark-settings.png)

## Preparation steps

### 14. Application preparation

The Catalog API editor shows two application-level PowerShell steps, **Validate fixture data** and **Warm product cache**. Both use **Wait** so launch follows their completion.

[![Application preparation](16-application-preparation.png)](16-application-preparation.png)

### 15. Fixture validation output

The console source picker shows the demo validation message from the second preparation step in the startup sequence.

[![Fixture validation output](17-preparation-output.png)](17-preparation-output.png)

### 16. Cache preparation output

The third preparation step has its own console output, where the demo script reports that the product cache is ready.

[![Cache preparation output](18-cache-preparation-output.png)](18-cache-preparation-output.png)

### 17. Shared preparation output

Catalog API inherits the Storefront group’s preparation step. Its output appears first in the API’s list of console sources.

[![Shared preparation output](19-group-preparation-output.png)](19-group-preparation-output.png)
