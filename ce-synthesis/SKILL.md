---
name: ce-synthesis
description: Manage Synthesis Git patchers or run pipelines through MO2.
compatibility: Windows x64.
---

# Synthesis

All commands require Synthesis to be closed.
`run` also requires MO2 to be closed to prevent an existing instance from intercepting the launch with a different profile or environment.
Let active work finish first.
If either application still needs to be closed, ask permission, then close it gracefully.

Work in this skill directory.
Select the folder containing `PipelineSettings.json` and a profile by nickname or ID.

```powershell
mise trust mise.toml
$folder = '<Synthesis folder>'
$pipeline = '<Synthesis profile>'
function syn { mise exec -- dotnet bin/ce-synthesis.dll $folder $pipeline @args }
```

## Manage patchers

```powershell
syn add '<HTTPS repository URL>' '<relative path to .csproj>' 'Synthesis - <name>'
syn update '<patcher nickname>'
syn remove '<patcher nickname>'
```

Give each patcher its own group by default.
The group name becomes the plugin name without the extension.
Separate groups read installed plugins, not each other's output from the same run.
When patchers need to share an output, append the next patcher with `syn add <url> <project> --into '<existing group>'`.

`add` uses the repository name as the patcher nickname and follows the default branch.
`update` takes the latest revision of the configured branch without changing automatic updates.
It requires Branch mode.
`remove` also removes the group if it becomes empty.

These commands edit only `PipelineSettings.json`.
Synthesis checks the project path and builds the patcher during `run`, not `add`.
Patcher settings live under `Data\<profile nickname>\<patcher nickname>\`.

## Run

Requires a Synthesis profile with `FormIdPersistence` set to `None`.

```powershell
syn run '<MO2 root>' '<MO2 profile>' '<game Data directory>'
```

Runs enabled Git patchers against the selected MO2 profile's virtual filesystem and load order.

On success, the last line gives the temporary directory containing `Output\` and `run.log`.
The runner does not install the generated plugins or change the MO2 load order, even if `UpdateLoadOrderAfterRun` is enabled.
