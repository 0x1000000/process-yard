# ProcessYard

**One place to run, monitor, and automate your development environment - for you and your AI coding agent.**

ProcessYard is a Windows desktop application for managing development stacks, background services, standalone tasks, and interactive command-line sessions.

Configure how your applications are prepared, launched, monitored, and stopped once, rather than maintaining a collection of startup commands, scripts, and terminal windows. Manage them from the desktop dashboard, the system tray, an AI coding agent through the built-in MCP server, or the HTTP API.

The built-in **Model Context Protocol (MCP) server** lets coding agents create and configure applications as well as run them. Watch your agent set up a development stack, start its services, investigate failures, and verify its changes - all from the same desktop dashboard you use yourself.

![ProcessYard dashboard showing running services and the React frontend watch console](docs/screenshots/processyard-watch-mode.png)

*Multiple services running together, with live output and continuous build monitoring.*

## Contents

- [Build from source](#build-from-source)
- [Getting started](#getting-started)
- [Why I built ProcessYard](#why-i-built-processyard)
- [Key features](#key-features)
- [Process orchestration](#process-orchestration)
  - [Continuous process monitoring](#continuous-process-monitoring)
  - [Example: a React frontend in watch mode](#example-a-react-frontend-in-watch-mode)
- [Lifecycle automation](#lifecycle-automation)
- [Console output and log monitoring](#console-output-and-log-monitoring)
- [MCP: let your AI agent configure and run your project](#mcp-let-your-ai-agent-configure-and-run-your-project)
  - [Start with an empty catalog](#start-with-an-empty-catalog)
  - [Validate changes in a running stack](#validate-changes-in-a-running-stack)
  - [Connect an AI agent](#connect-an-ai-agent)
- [Interactive CLI sessions](#interactive-cli-sessions)
  - [Example: managing a remote server over SSH](#example-managing-a-remote-server-over-ssh)
- [Keep configuration with the project](#keep-configuration-with-the-project)
  - [ProcessYard uses ProcessYard](#processyard-uses-processyard)
- [HTTP API](#http-api)
- [Desktop and system tray](#desktop-and-system-tray)
- [License](#license)
- [Screenshot gallery](docs/screenshots/README.md)

## Build from source

The installation path documented here is to build from source.

### Requirements

- Windows x64.
- [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0), with **10.0.403** recommended by the project author. The repository's `global.json` specifies 10.0.100 with `latestFeature` roll-forward; 10.0.403 is not a strict build requirement.
- [Visual Studio Build Tools](https://visualstudio.microsoft.com/downloads/) or Visual Studio with the **Desktop development with C++** workload, including its default components (MSVC and the Windows SDK). These tools are required to publish the Avalonia application using .NET Native AOT.

Clone the repository and run the following commands in Command Prompt:

```cmd
git clone https://github.com/0x1000000/process-yard.git
cd process-yard
build-release.cmd
out\Release\process-yard.exe
```

The build produces a Windows x64 Native AOT executable in `out\Release`. The published application does not require a separate .NET runtime installation.

## Getting started

After building and launching ProcessYard, try a simple command to verify that process execution and output capture work:

1. Choose **Create application**, enter a name and ID, and enable **Run application** under **Launch**.
2. Set the executable to `dotnet.exe` and enter `--info` on its own argument line.
3. Save and start the application. Open its Console tab to see the SDK information, even after the command finishes.

Next, add a long-running application with its executable, working directory, and arguments. Organize applications into a group to start them together, then add preparation steps, readiness markers, and watched logs as needed.

Follow the [setup guide](docs/setup.md) to configure a project, or [connect your coding agent](#connect-an-ai-agent) and ask it to configure the project for you. For a visual walkthrough, browse the [screenshot gallery](docs/screenshots/README.md).

## Why I built ProcessYard

I was tired of having dozens of console windows open on my desktop.

Working on a full-stack project meant running backend services, frontend development servers, background workers, build scripts, and supporting tools. Each had its own startup commands, configuration, and output.

Windows Terminal made the situation a little better, but it didn't solve the underlying problem. Organizing terminal windows is not the same as managing the applications running inside them.

I wanted a single place where I could define my development environment, start and stop entire projects, monitor their state, and inspect their output without constantly switching between terminals.

AI coding agents made this idea even more useful. Instead of asking an agent to rediscover how to build, run, and monitor a project every time, I wanted it to work with the same applications and configurations that I use myself - or create those configurations for me in the first place.

## Key features

| Capability | What it gives you |
| --- | --- |
| **Process orchestration** | Start and stop entire development stacks, control startup order, run independent services in parallel, and wait for readiness. |
| **Lifecycle automation** | Automate builds, preparation, tests, and cleanup with PowerShell, conditional execution, and shared resource locks. |
| **Console output and log monitoring** | Inspect live process output and application log files from the desktop or through MCP. |
| **Continuous process monitoring** | Track repeated build or processing cycles without restarting long-running applications. |
| **Project-owned configuration** | Keep reusable environment definitions alongside source code and combine multiple projects in one catalog. |
| **AI agent integration** | Let coding agents create and modify project configurations, orchestrate processes, and inspect runtime output through MCP. |
| **Interactive CLI sessions** | Send commands to compatible running processes, including configured SSH sessions, and wait for their responses. |
| **HTTP API** | Integrate process management and monitoring with scripts and external tools. |
| **Desktop and system tray** | Keep your applications running in the background with their status and controls readily available. |

## Process orchestration

Starting a multi-service project often involves more than launching several executables. Services may need to be built first, initialized in a particular order, or left running until another component is ready.

ProcessYard organizes applications into nested groups so you can manage a complete stack or an individual component without remembering its startup commands.

Consider a project with a backend API, a frontend development server, and a background worker:

- Start the API and wait for its readiness message, such as `Now listening on:`.
- Launch the frontend after the API becomes ready.
- Start an independent worker in parallel while the API initializes.
- Monitor all three applications and restart only the affected component when necessary.

**Readiness timeout.** If the API does not print its readiness marker before the configured deadline, ProcessYard reports a startup timeout and can continue to the next application in the startup order.

![Catalog API console showing the Waiting for readiness keyword message and the Awaiting startup keyword status](docs/screenshots/04-api-starting.png)

*Catalog API is still loading its fixtures. ProcessYard waits for `Listening on` on stdout before marking the API as running.*

Applications and groups can also be excluded from parent lifecycle actions when they need to be managed independently.

![Running storefront development stack with a frontend watcher and nested backend group](docs/screenshots/06-storefront-running.png)

*Manage the entire stack or individual applications from the same dashboard.*

### Continuous process monitoring

A running process is not necessarily a healthy or successful one. A frontend development server, for example, can remain alive even when its latest compilation fails.

ProcessYard can monitor processing, success, and error markers in console output across repeated execution cycles. This makes it possible to track builds, watch-mode tools, and other long-running applications without restarting them after each operation.

### Example: a React frontend in watch mode

For an existing React project with a `dev` script that runs Vite, install Node.js and npm on Windows, then configure a frontend application in ProcessYard:

| Setting | Example |
| --- | --- |
| Working directory | Your React project directory |
| Preparation (optional, when dependencies need installing) | PowerShell step running `npm ci` for a project with a lockfile |
| Executable | `npm.cmd` |
| Arguments (one per line) | `run`, then `dev` |
| Readiness | A stable substring of Vite's startup output, such as `Local:` |

The `dev` script starts Vite's Node.js development server. It stays running and serves changes as you or your agent edit the source. Its console remains available in the dashboard and through MCP.

For a frontend toolchain that reports compilation start, success, and failure, configure continuous monitoring with the corresponding output markers. For example, a React project using a Webpack-based development server may emit `Compiling...`, `Compiled successfully`, and `Failed to compile`. Use the actual output of your toolchain rather than assuming every React development server emits these markers. Vite's ordinary hot-update messages alone do not establish that a full build or type check succeeded.

An agent can inspect the next compilation result, investigate errors, and make further changes without restarting the frontend server. For Vite projects, it can also run a separately configured build or type-check task when stronger validation is needed.

![ProcessYard showing a webpack compile error in Storefront Frontend and the Waiting after failure status](docs/screenshots/10-watch-error.png)

In this example, webpack reports that `src/App.jsx` imports a missing `./ProductCard` module. A connected coding agent can call ProcessYard's MCP tool `get_step_output` for the frontend's launch step to read the same compiler diagnostic. The watcher stays active and rebuilds when the agent fixes the import.

## Lifecycle automation

Application startup and shutdown can include their own automation pipelines. Use them to compile code, generate files, validate configuration, prepare dependencies, or clean up resources after execution.

- **Shared preparation:** define group-level PowerShell steps that run once per startup operation for the applications that inherit them.
- **Application-specific steps:** add preparation and cleanup scripts with their own working directories and environment variables.
- **Execution modes and conditions:** wait for prerequisites or run detached scripts; execute steps on success, failure, or regardless of the result.
- **Resource coordination:** use named locks to serialize waiting scripts that operate on shared resources, such as a build directory.
- **Standalone tasks:** run builds, tests, code generation, or maintenance scripts without launching a persistent application.

Failed shared prerequisites prevent dependent applications from starting while independent branches can proceed. Environment variables can be inherited from groups and overridden for individual steps.

![Application preparation pipeline with fixture validation and cache preparation](docs/screenshots/16-application-preparation.png)

*Define preparation steps as part of an application's lifecycle rather than maintaining separate manual startup instructions.*

ProcessYard also manages Windows process trees, supports graceful shutdown through Ctrl+Break or window-close requests, and can run cleanup steps after the main process exits. Steps use standard privileges by default, with optional inheritance of ProcessYard's existing elevation.

## Console output and log monitoring

ProcessYard provides access to two distinct sources of runtime information: the output captured from managed processes and the log files written by applications. Both are accessible from the desktop and through MCP.

### Console output

Inspect the output of each preparation, launch, or cleanup step separately. Follow live stdout and stderr, filter streams independently, preserve ANSI colors, pause scrolling, and copy diagnostics. Configurable retention limits keep the output buffer bounded.

### Application log files

Applications often write their most useful diagnostic information to files rather than the console. Configure a watched log using a directory and filename pattern, and ProcessYard follows the selected file as logs are replaced or rotated.

Log monitoring works independently of process execution. You can inspect a configured log even when its associated application is stopped, or use it to monitor an application launched outside ProcessYard.

![Order Worker log viewer displaying application events from a watched file](docs/screenshots/13-worker-log.png)

*Follow application log files independently of captured console output.*

Through MCP, an agent can read, filter, and search retained console output and watched log tails using regular expressions. It does not need separate instructions about where each application stores its logs. You can inspect the same diagnostic information from the desktop while the agent investigates a problem.

## MCP: let your AI agent configure and run your project

Coding agents can modify source code, but running and validating a project often requires additional knowledge: build commands, startup order, environment variables, readiness conditions, and log locations.

ProcessYard makes that knowledge available through its built-in Model Context Protocol (MCP) server. Instead of explaining your environment in every conversation, configure it once and let the agent discover and operate it.

### Start with an empty catalog

You don't even have to configure the applications yourself. Give a coding agent access to your project source and connect it to ProcessYard over MCP. Then ask it to:

> Inspect this repository and create a ProcessYard group for the project. Configure the backend, frontend in watch mode, and any required workers. Set up preparation steps, working directories, startup order, readiness checks, and log monitoring based on the actual project. Save the configuration alongside the source code, register it in ProcessYard, and start the stack. Investigate any startup failures and verify that the applications are ready.

The agent can inspect the repository using its normal coding tools and use ProcessYard's MCP tools to create or update the catalog, register project files, launch processes, and inspect their results. You can watch the catalog take shape, see services start, and follow their output in the desktop UI. The resulting configuration remains available for you and future agent sessions.

### Validate changes in a running stack

After asking an agent to modify a frontend and backend, you can follow up with:

> Start the Storefront stack, wait for the backend to become ready, and check whether the frontend builds successfully. If something fails, inspect the relevant console output and application logs, fix the problem, and restart the affected services.

The agent can use ProcessYard to:

- Discover applications, groups, and their configurations.
- Start, stop, and restart individual applications or start and stop groups.
- Inspect runtime states and wait for specific state transitions, including a new transition after a restart or rebuild.
- Read and search console output and application logs.
- Execute configured build, test, and maintenance tasks.
- Create, update, move, and delete catalog definitions, and register project configuration files.
- Communicate with compatible running command-line applications.

You retain access to the same applications and their output through the desktop dashboard. Processes can continue running between agent requests rather than being tied to individual agent tool calls.

### Connect an AI agent

1. Open **Settings → Local automation (MCP)** in ProcessYard and start the MCP listener.
2. Copy the MCP endpoint and bearer token. You can also configure the listener to start automatically with ProcessYard.
3. Add ProcessYard as an HTTP MCP server in your agent's user-level configuration.

For example, with Codex, add the following to `%USERPROFILE%\.codex\config.toml`:

```toml
[mcp_servers.process-yard]
url = "http://127.0.0.1:5189/mcp"
http_headers = { Authorization = "Bearer <token>" }
```

Replace the endpoint if you use a different port, and substitute your own token. The listener binds to loopback and requires bearer-token authentication.

<details>
<summary>GitHub Copilot CLI configuration</summary>

Add the server to `%USERPROFILE%\.copilot\mcp-config.json`:

```json
{
  "mcpServers": {
    "process-yard": {
      "type": "http",
      "url": "http://127.0.0.1:5189/mcp",
      "headers": { "Authorization": "Bearer <token>" },
      "tools": ["*"]
    }
  }
}
```

</details>

<details>
<summary>Claude Code configuration</summary>

Add the server to `%USERPROFILE%\.claude.json`:

```json
{
  "mcpServers": {
    "process-yard": {
      "type": "http",
      "url": "http://127.0.0.1:5189/mcp",
      "headers": { "Authorization": "Bearer <token>" }
    }
  }
}
```

</details>

Merge the entry into your existing configuration rather than replacing other configured servers. Treat the bearer token as a credential; an authorized client can control applications and modify their definitions.

## Interactive CLI sessions

ProcessYard can do more than launch and monitor processes. With standard input enabled, an AI agent can send commands to a running command-line application and wait for its response through MCP.

This is useful for persistent shells, REPLs, administrative consoles, custom CLI applications, and SSH connections.

### Example: managing a remote server over SSH

Configure an SSH client in ProcessYard with your usual connection settings and non-interactive authentication. For example, an OpenSSH client configured for key-based authentication and a remote shell that supports redirected input and output can be launched with arguments such as:

```cmd
ssh -T -o BatchMode=yes user@dev-server sh
```

Enable standard input for the application and, if appropriate, configure `exit` as its shutdown command. The agent can then discover the configured session and interact with it through MCP.

> Use the Development Server SSH session to check disk usage and uptime. Report any problems without changing the server configuration.

The advantages are practical:

- **Configure access once.** Connection settings and authentication can be established outside the agent's prompts.
- **Avoid sharing credentials in prompts.** The agent does not need to be given a password or private key to use an authenticated session.
- **Reuse the connection.** Subsequent requests can operate on the same running session.
- **Observe the interaction.** Follow the session's captured output in ProcessYard while the agent works.

MCP exposes `send_app_input` to send a single line to a running process and `wait_for_output` to wait for an exact output line. For shell commands, a unique completion marker can help the agent distinguish a finished command from a process that is still running. For example, in a POSIX shell:

```sh
df -h; rc=$?; printf '\nPY_EXIT_CODE:%s\nPY_DONE_example\n' "$rc"
```

The agent waits for the exact line `PY_DONE_example`, then reads the retained output and checks the preceding `PY_EXIT_CODE:` line. The fixed completion marker is emitted whether the command succeeds or fails. Use a fresh marker for each operation; an optional sequence cursor can restrict the wait to new output.

These are line-oriented sessions using redirected stdin and stdout/stderr, not full terminal emulation. Programs requiring a PTY, interactive password prompts, or full-screen terminal interfaces may not be compatible. The SSH example assumes an already configured authentication method and trusted host key. An agent using a session acts with that session's permissions; ProcessYard is not a credential isolation or command sandbox.

## Keep configuration with the project

Development environment configuration belongs with the project that uses it. ProcessYard can store a top-level group in a separate JSON file and link it into the desktop catalog.

You can create, edit, copy, and move catalog entries, or drag and drop them to reorder applications and reorganize groups.

This lets you version-control startup commands, preparation scripts, readiness rules, environment settings, and log locations alongside your code. Multiple project catalogs can coexist in the same ProcessYard instance.

- Use namespaces to avoid ID collisions between linked configuration files.
- Use `%PROCESS_YARD_CONFIG_DIR%` to reference paths relative to the owning configuration file.
- Share environment variables through nested groups and override them where needed.
- Reference an existing application from another group using an application link, without creating a duplicate running instance.
- Reload externally edited group files or unlink them without deleting the underlying files.

### ProcessYard uses ProcessYard

The repository includes its own [process-yard.json](process-yard.json), which you can link into your catalog to work on ProcessYard itself.

It defines separate unit and integration test groups, with tasks for Core, Automation, and Windows integration tests. These are script-only applications that run `dotnet test` from the repository directory. The test groups are excluded from parent lifecycle actions, so they can be run deliberately rather than as a side effect of starting the parent group.

The configuration also contains a Release rebuild task. Its detached PowerShell step requests shutdown of the running ProcessYard instance through a named pipe, waits for it to exit, publishes a new Release build, and launches the rebuilt executable if publishing succeeds. Build progress and errors are written to `.ai/rebuild-release.log`.

This is a concrete example of using ProcessYard for more than long-running services: the same catalog can contain repeatable development tasks and even automate rebuilding and relaunching ProcessYard itself. A coding agent can discover and invoke these tasks through MCP rather than reconstructing their commands.

Keep secrets out of shared configuration files.

## HTTP API

The built-in local automation listener also exposes a bearer-authenticated HTTP API for scripts and other tools that do not use MCP.

Start with `GET /api/v1/managed-apps` to discover managed applications. The API provides individual lifecycle operations, console output, watched log tails, and selected log file paths.

On the configured listener, use:

- `/scalar` - API reference.
- `/openapi/v1.json` - OpenAPI specification for programmatic integration.

With the default port, the API reference is available at `http://127.0.0.1:5189/scalar` while the listener is running.

## Desktop and system tray

Use the dashboard to see application states, elapsed times, and group summaries in tile or table views. Closing the dashboard leaves ProcessYard and its managed applications running in the system tray. Explicitly exiting ProcessYard stops its managed processes.

The application also supports lifecycle notifications, light and dark themes, persistent window layout, Windows sign-in startup, and rotating internal diagnostic logs.

## License

ProcessYard is released under the [MIT License](LICENSE).
