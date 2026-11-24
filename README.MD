# ProcessYard

**One place to run your development stack — for you and your coding agent.**

[![ProcessYard in dark mode with three running project groups and a live frontend rebuild](docs/screenshots/processyard-watch-mode.png)](docs/screenshots/processyard-watch-mode.png)

ProcessYard is a Windows desktop app for managing local development processes. Instead of juggling terminal windows for your frontend, backend, workers, and build scripts, you can organize them into groups, start them together, and monitor their output in one place.

It also includes a built-in **Model Context Protocol (MCP) server**, allowing AI coding agents to run and inspect your applications using the same configuration.

[Browse the screenshot gallery](docs/screenshots/README.md) to see a multi-service stack start, stream logs, and rebuild a frontend in watch mode.

## Why ProcessYard?

Working on a project with multiple services often means remembering startup commands, running things in the right order, and finding the right console when something breaks.

ProcessYard lets you configure that setup once and reuse it, whether you're testing changes yourself or asking a coding agent to do it.

You can:

- **Manage your stack:** Organize applications into groups, configure startup order, and start, stop, or restart individual processes or entire groups.
- **Configure startup pipelines:** Run preparation scripts, set environment variables, and define launch commands and readiness conditions.
- **Keep an eye on everything:** Switch between live console outputs, inspect errors, and follow log files without opening separate terminals.
- **Work with coding agents:** Let agents discover your applications, control processes, check their status, and read console output and logs through MCP.

## Let your coding agent handle the testing

Imagine you've asked an agent to modify both a React frontend and its backend API.

Instead of explaining how to launch everything, you can simply tell it to use your ProcessYard group. The agent can discover the configured applications, start them in the right order, wait for the backend to become ready, and run its tests.

If something fails, it can inspect the relevant process output, investigate the problem, and restart the affected service.

Meanwhile, you can see exactly what's running and follow the same output in the desktop UI.

## Build from source

On Windows, install the .NET 10 SDK and the Visual Studio C++ build tools with the **Desktop development with C++** workload. From the repository root, run this command in Command Prompt.

```cmd
build-release.cmd
```

The script publishes the Windows x64 Release build to `out\Release`. Open `out\Release\process-yard.exe` to launch it.

ProcessYard is built with .NET and published using Native AOT. The published executable runs without a separate .NET runtime installation.

When upgrading from a build with the previous filename, update any shortcuts or external launch commands to point to `process-yard.exe`. If you enabled startup at sign-in, open **Settings → Windows sign-in** in the new build, clear the startup checkbox, and apply to remove the old entry. Then check it again, select your preferred elevation setting, and apply to register the new path. Run ProcessYard as administrator if the previous entry or the new setting uses administrator startup.

## Connect your coding agent

1. In ProcessYard, open **Settings → Local automation** and make sure **Enable local automation** is checked. If you changed a setting, save it and restart ProcessYard.
2. Copy the loopback URL from **Automation binding** and append `/mcp`. With the default binding, the full MCP URL is `http://127.0.0.1:5189/mcp`.
3. Select **Reveal bearer token** and copy the token. In your agent's MCP settings, add an HTTP server using the full MCP URL and set the `Authorization` header to `Bearer <token>`, replacing `<token>` with the copied value.

The examples below use the default MCP URL. If you already have other servers configured, add the `process-yard` entry alongside them in your user-level settings.

### GitHub Copilot CLI

Edit `%USERPROFILE%\.copilot\mcp-config.json`. [GitHub Copilot CLI MCP configuration](https://docs.github.com/en/copilot/reference/copilot-cli-reference/cli-command-reference#mcp-server-configuration)

```json
{
  "mcpServers": {
    "process-yard": {
      "type": "http",
      "url": "http://127.0.0.1:5189/mcp",
      "headers": {
        "Authorization": "Bearer <token>"
      },
      "tools": ["*"]
    }
  }
}
```

### Codex

Edit `%USERPROFILE%\.codex\config.toml`. [Codex MCP configuration](https://developers.openai.com/codex/mcp)

```toml
[mcp_servers.process-yard]
url = "http://127.0.0.1:5189/mcp"
http_headers = { Authorization = "Bearer <token>" }
```

### Claude Code

Edit `%USERPROFILE%\.claude.json`. [Claude Code MCP configuration](https://code.claude.com/docs/en/mcp)

```json
{
  "mcpServers": {
    "process-yard": {
      "type": "http",
      "url": "http://127.0.0.1:5189/mcp",
      "headers": {
        "Authorization": "Bearer <token>"
      }
    }
  }
}
```

Once connected, your agent can:

- List groups and find the applications and links they contain.
- Inspect application definitions, including preparation steps, launch commands, and readiness settings.
- Start, stop, or restart an individual application, or start and stop a group.
- Check runtime status and wait for an application to reach a requested state.
- Read console output for a specific step, read watched log output, and find the selected log file.
- Create, update, move, or delete application, group, and link definitions.

## Set up a project in the app

### Groups, subgroups, and applications

- **Create a group.** In the catalog, use **Create group** at the top level and give it a name, such as `My Web App`. Use the group's start and stop actions to manage its participating components together.
- **Add a subgroup.** Select an existing group and use **Create group** inside it. For example, put the API and workers in a `Backend` subgroup and keep the frontend alongside it.
- **Keep a root group in a separate file.** At the top level, choose **Create group in file…** to save a new group's definition in a separate JSON file and register it in the current catalog. Choose **Link existing group file…** and select the JSON file to add an existing group. A linked file appears as a top-level group, and you can keep its configuration with the project it belongs to.
- **Add an application.** Use **Create application** at the top level or inside a group. In **General**, set the name and ID and optionally add a description. Create a separate application for each process you want to control and inspect individually, such as the API and the frontend dev server.

### Group settings

Select a group in the catalog and choose **Edit group** to configure it.

| Setting | What it controls |
| --- | --- |
| **Name** and **ID** | The name is what you see in the catalog. The ID identifies the group in the configuration and through MCP. |
| **Parent group** | Choose **Root** for a top-level group, or choose another group to nest it under. |
| **Include in folder actions** | Include this group when you start, stop, or restart active processes from a parent group or the catalog root. Clear it for a group you want to manage separately. You can still run actions on the group directly. |
| **Allow parallel start** | Let this group start alongside its siblings during a parent or root startup. The applications and subgroups inside it still follow their own startup settings. Leave this off when this group needs to wait for an earlier sequential sibling. |
| **Disregard ancestor preparation** | Skip preparation steps from groups above this one when starting its applications. This group's own preparation steps still run, along with any applicable steps from groups nested inside it. |
| **Preparation steps** | Add shared PowerShell scripts that run before applications that inherit them. Each group's shared steps run once per startup action that needs them. For example, use a shared step to generate files that several services use. |
| **Namespace** | For the root of a linked group file, optionally prefix the IDs defined in that file. This helps keep IDs distinct when you link multiple projects into one catalog. |

### PowerShell preparation steps

Open **Preparation** in the application editor and add a step for each task that should run before launch. For example, add a `dotnet build` step for the API and set its working directory to the backend project. Each step can have its own PowerShell script, working directory, and environment overrides. Keep steps enabled when they should run as part of startup.

Use **Wait** when the next step needs the script to finish. Use **Detached** when startup can continue while the script runs. You can also put shared preparation on a group when it belongs to the group as a whole.

### Main launch and output monitoring

In **Launch**, enable **Run application** and set the executable, working directory, arguments, and any environment overrides. Enter one argument per line. For example, a frontend can use `npm.cmd` as the executable, with `run` and `dev` on separate lines and the frontend folder as its working directory.

Choose an **Output monitoring** mode based on what the process prints:

| Mode | When to use it |
| --- | --- |
| **None** | Use this when you just need to run the process and read its live output. |
| **Startup readiness** | Use this to detect when initialization finishes. Set a startup keyword, such as `Now listening on:`, choose whether to look for it on stdout, stderr, or both, and set a readiness timeout. ProcessYard waits for the keyword and reports a timeout if it does not arrive in time. |
| **Continuous processing** | Use this as watch mode for a process that stays running and does repeated work, such as a build watcher. Set the success and error keywords and, if the tool prints one, a processing keyword. Each matching message updates the status as the tool starts work, completes it, or reports an error. |

You can watch live console output in all three modes. To follow a log written to disk, enable **Watch log file** in **Log Watcher** and enter the folder and filename mask.
