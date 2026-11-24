# ProcessYard screenshots

These screenshots follow three sample development projects through setup, startup, live output, and a frontend rebuild. All screens use ProcessYard’s Dark theme and synthetic demo data.

## Live watch mode

Storefront, Fulfillment, and Operations are expanded with all seven processes active. The selected Frontend Watcher shows its color-coded console mid-build, with earlier successful rebuilds visible in the same session.

[![Three running project groups with Frontend Watcher rebuilding](processyard-watch-mode.png)](processyard-watch-mode.png)

## 1. Catalog overview

Storefront, Fulfillment, and Operations are top-level groups. Their counters summarize the state of the seven demo processes.

[![Catalog overview](01-catalog.png)](01-catalog.png)

## 2. Storefront stack

The expanded catalog shows the frontend watcher and the Backend subgroup, with Catalog API and Checkout API nested inside.

[![Storefront stack](02-storefront.png)](02-storefront.png)

## 3. Shared preparation

The Storefront group runs a PowerShell preparation step to load demo configuration before starting its processes.

[![Shared preparation](03-group-preparation.png)](03-group-preparation.png)

## 4. Waiting for API readiness

Catalog API has started. ProcessYard waits for the configured `Listening on` message before marking the API as running.

[![Waiting for API readiness](04-api-starting.png)](04-api-starting.png)

## 5. Live API console

The readiness message, health check, and synthetic product output are visible in the running API’s console.

[![Live API console](05-api-console.png)](05-api-console.png)

## 6. Running Storefront stack

The Storefront group view shows its running processes and provides controls for starting, stopping, and restarting the stack.

[![Running Storefront stack](06-storefront-running.png)](06-storefront-running.png)

## 7. Watcher waiting for an edit

The first frontend build succeeded. The watcher keeps running and waits for an edit to `storefront.json`.

[![Watcher waiting for an edit](07-watch-idle.png)](07-watch-idle.png)

## 8. Pending changes

The watcher detected a source edit and queued a rebuild. Its console reports the pending change before compilation starts.

[![Pending changes](08-watch-pending.png)](08-watch-pending.png)

## 9. Recompiling in watch mode

ProcessYard switches the frontend to Processing when the watcher prints its compilation marker.

[![Recompiling in watch mode](09-watch-compiling.png)](09-watch-compiling.png)

## 10. Build failure

The console identifies the source file and the JSON syntax error. The watcher stays active so it can rebuild after the next edit.

[![Build failure](10-watch-error.png)](10-watch-error.png)

## 11. Successful rebuild

Fixing the JSON triggers another build. ProcessYard returns the watcher to Waiting after success.

[![Successful rebuild](11-watch-recovered.png)](11-watch-recovered.png)

## 12. Continuous processing configuration

The frontend launch editor shows the output markers that ProcessYard uses to track compilation, successful builds, and errors.

[![Continuous processing configuration](12-watch-configuration.png)](12-watch-configuration.png)

## 13. Watched order log

The Fulfillment order worker’s log records an order, inventory reservation, and shipment as the worker processes synthetic data.

[![Watched order log](13-worker-log.png)](13-worker-log.png)

## 14. Operations stack

The Operations group shows the Admin Console and Reporting API together, with controls for running them as a group.

[![Operations stack](14-operations.png)](14-operations.png)

## 15. Dark appearance

The appearance settings show the selected Dark theme used throughout the gallery.

[![Dark appearance](15-dark-settings.png)](15-dark-settings.png)

## Preparation steps

### 16. Application preparation

The Catalog API editor shows two application-level PowerShell steps, **Validate fixture data** and **Warm product cache**. Both use **Wait** so launch follows their completion.

[![Application preparation](16-application-preparation.png)](16-application-preparation.png)

### 17. Fixture validation output

The console source picker shows the demo validation message from the second preparation step in the startup sequence.

[![Fixture validation output](17-preparation-output.png)](17-preparation-output.png)

### 18. Cache preparation output

The third preparation step has its own console output, where the demo script reports that the product cache is ready.

[![Cache preparation output](18-cache-preparation-output.png)](18-cache-preparation-output.png)

### 19. Shared preparation output

Catalog API inherits the Storefront group’s preparation step. Its output appears first in the API’s list of console sources.

[![Shared preparation output](19-group-preparation-output.png)](19-group-preparation-output.png)
