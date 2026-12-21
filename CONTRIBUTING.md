# Contributing

## Report a problem or suggest a feature

Report suspected vulnerabilities [privately](SECURITY.md). For other issues, search existing reports first. Include your OS, app version and package format with bug reports. For feature requests, describe what you want to do and where the current workflow gets in the way.

Use sample names and links. Keep personal paths, credentials, profile data and raw logs out of issues, screenshots and commits.

## Submit a change

1. Branch from `develop`. Keep each change focused, follow `.editorconfig` and use Conventional Commits.
2. Add offline tests for the behavior you change. Keep Core portable and place platform code behind adapters. Use Avalonia MVVM for desktop changes.
3. Run the [README checks](README.md#development). For UI changes, try both light and dark themes, resize the window and complete the workflow with the keyboard.
4. Open a pull request against `develop`. Describe the user impact, how to test it and any checks you skipped. Leave build outputs out of the commit.

For plugin work, start with [Writing a plugin](docs/plugins.md). Treat plugins as privileged code. Keep user consent, storage and transfers in the host and use typed contracts across the plugin boundary.

To refresh the README screenshots, set `DAUNLOADER_TEST_FRAMES` to an existing empty directory and run `dotnet test tests/Daunloader.Desktop.Tests --filter FullyQualifiedName~ReleaseScreenshots`. Inspect both images before copying them into `docs/images`.
