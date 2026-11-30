# Timelapse (personal fork)

This clone is a personal fork of Saul Greenberg's Timelapse. The owner runs a customised build and still pulls in the author's updates.

## Remotes and branches

- `upstream` is the author's repository, `saulgreenberg/Timelapse`. Read from it only. Never push to it and never open a pull request against it.
- `origin` is the fork, `jordan-erisman/Timelapse`.
- `develop` mirrors `upstream/develop` exactly. Never commit to it. A local pre-commit hook rejects commits there.
- `custom` is the author's code plus the local changes. It is the branch that gets built and run.

## Making a change

1. Start from an up-to-date `custom`: `git checkout custom && git pull`.
2. Create a short branch off `custom`.
3. Open the pull request in the fork with `custom` as the base. GitHub offers the author's repository as the default target for a fork, so set `jordan-erisman/Timelapse` and `custom` explicitly.

Small changes the owner asks for directly can be committed straight to `custom`.

## Pulling in the author's updates

Run `Scripts\update-from-upstream.bat`. It fast-forwards `develop` from `upstream`, pushes it to the fork, and merges it into `custom`. Merge, do not rebase: `custom` is already published.

Conflicts are most likely in the files the local changes touch: `TimelapseKeyboardShortcuts.cs`, `ImageCache.cs`, `TimelapseWindow.xaml`, and the two `Build.bat` scripts. Keep the local behaviour when resolving them, then rebuild and check it still works.

## Keeping the difference from upstream small

Every line that differs from upstream is a possible future conflict.

- Do not reformat, rename, or tidy the author's code.
- Leave `global.json`, the `.csproj` files, and other shared configuration as upstream has them unless a change is required.
- Prefer adding new members and files over rewriting existing ones.

## Build and run

```
dotnet build src\Timelapse\Timelapse.csproj -c Release
src\Timelapse\bin\Release\net10.0-windows\win-x64\Timelapse.exe
```

The build needs a .NET 10 SDK at 10.0.301 or newer and a Visual Studio installation with the C++ tools (the Build Tools edition is enough). Close any running Timelapse before building, because it locks the output files.

## Testing

Do not open the owner's real image set to test. Copy a few hundred images and a trimmed copy of the `.ddb` and `.tdb` to a temporary folder and open that. The saved folder selection inside a trimmed `.ddb` must match files that exist in it, or the app hangs on "Querying the database".

## This file

The upstream `.gitignore` ignores `CLAUDE.md`. This one is tracked on `custom` anyway, added with `git add -f`, so that `.gitignore` stays identical to upstream. Edits to it are committed like any other change.
