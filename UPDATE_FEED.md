# Update feed

Desktop and CLI read public release metadata from
`https://raw.githubusercontent.com/fejdraus/CreatioHelper/update-feed/releases.json`.
Archives still download directly from the release's `browser_download_url`.
Clients do not call the GitHub REST API or require a GitHub token.

The `Publish update feed` workflow generates the JSON array in the `update-feed`
branch. It uses the workflow's `GITHUB_TOKEN` with `contents: write`, paginates
published releases, and includes Desktop and CLI tags and uploaded asset URLs.
Version and channel selection remain in the clients. This avoids losing older
Desktop releases when many CLI releases are published, or vice versa.

The shared build workflow explicitly calls feed publication after all release
assets have uploaded. This is necessary because releases created with
`GITHUB_TOKEN` do not trigger another release workflow. Manual release changes
also refresh the feed through release events. After uploading or removing assets
on an existing release manually, run **Publish update feed** to refresh its URLs.

On first rollout, merge these changes and run **Publish update feed** using
`workflow_dispatch` to seed existing releases, or let the next successful release
populate it. Ensure repository rules permit Actions to create and update the
`update-feed` branch. No Pages setup or separate hosting is needed.

Raw content can take a few minutes to refresh in caches. If the feed cannot be
read, Desktop reports the check failure and CLI silently skips its optional
update notice. There is no REST API fallback that could reintroduce the shared
IP rate limit. Older installed versions keep using the old check until upgraded.

Checks:

```powershell
dotnet test tests/CreatioHelper.UnitTests/CreatioHelper.Tests.csproj --filter 'FullyQualifiedName~UpdateFeedTests|FullyQualifiedName~UpdateServiceTagTests|FullyQualifiedName~DesktopUpdateAssetsTests|FullyQualifiedName~CliUpdateCheckTests'
node --test .github/scripts/publish-update-feed.test.cjs
```
