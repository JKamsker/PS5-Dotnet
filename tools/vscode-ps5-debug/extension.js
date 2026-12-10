// Debug adapter for the "ps5-dotnet" type: runs `python port/ide.py adapter <project>`, which starts netcoredbg in the
// build container and passes DAP through stdin/stdout. Install: python port/ide.py install-vscode
const path = require("path");
const vscode = require("vscode");

// netcoredbg wants a process id to attach to. The runtime on the console is found through the TCP transport, so any
// id works; this one is above Linux's pid_max, so it can never name a process on the machine running netcoredbg.
const REMOTE_PROCESS_ID = 99999999;

function repoFolder(session) {
    return session.configuration.repo || (session.workspaceFolder && session.workspaceFolder.uri.fsPath);
}

function activate(context) {
    context.subscriptions.push(vscode.debug.registerDebugConfigurationProvider("ps5-dotnet", {
        resolveDebugConfiguration(folder, config) {
            config.processId = config.processId || REMOTE_PROCESS_ID;
            return config;
        }
    }));
    context.subscriptions.push(vscode.debug.registerDebugAdapterDescriptorFactory("ps5-dotnet", {
        createDebugAdapterDescriptor(session) {
            const repo = repoFolder(session);
            if (!repo) {
                throw new Error("Set \"repo\" in the launch configuration to the PS5-Dotnet checkout.");
            }
            const c = session.configuration;
            const args = [path.join(repo, "port", "ide.py"), "adapter", c.project];
            if (c.port) {
                args.push("--debug-port", String(c.port));
            }
            return new vscode.DebugAdapterExecutable(c.python || "python", args, { cwd: repo });
        }
    }));
}

module.exports = { activate, deactivate() {} };
