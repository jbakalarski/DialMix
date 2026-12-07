# Development

Prerequisites: Windows 10 or later, .NET 8 SDK or newer, Node.js 20 or newer, and npm.

```powershell
dotnet restore
dotnet build
npm install
npm test
npm run package
```

Run the service with `dotnet run --project src/DialMix`. Open `http://127.0.0.1:17842` for the dashboard. Install `dist/DialMix.streamDeckPlugin` through OpenDeck's plugin manager.

`npm run package` publishes the current Release build of the DialMix service before creating the plugin archive. This keeps the bundled API and property inspector in sync.

## Publishing a release

GitHub Actions creates a draft release when a semantic version tag is pushed. Update the version in `package-lock.json` and `plugin/com.jbakalarski.dialMix.sdPlugin/manifest.json`, commit the changes, and create a matching tag such as `v1.2.0` on that commit:

```powershell
git tag -a v1.2.0 -m "Release v1.2.0"
git push origin main v1.2.0
```

The workflow verifies that the plugin manifest version matches the tag, builds and validates the package, generates notes since the previous version tag, and creates a new draft named `DialMix v1.2.0`. Existing releases are not modified. Review the generated notes and package, then publish the draft manually on GitHub.

To rebuild an existing tag, open **Actions → Build and draft release → Run workflow**, select the `main` branch, and enter the tag in the `release_tag` field, for example `v1.2.0`. The workflow checks out that tag and creates a new draft release without moving or modifying the tag or existing releases.
