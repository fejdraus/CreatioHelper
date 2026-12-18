// Keep the feed compatible with the release fields consumed by Desktop and CLI.
module.exports = async ({ github, context, core }) => {
  const repo = context.repo;
  const branch = 'update-feed';
  const path = 'releases.json';
  const releases = await github.paginate(github.rest.repos.listReleases, {
    ...repo, per_page: 100,
  });
  const feed = releases
    .filter(release => !release.draft && /^(desktop|cli)-v/i.test(release.tag_name))
    .map(release => ({
      tag_name: release.tag_name,
      prerelease: release.prerelease,
      html_url: release.html_url,
      assets: release.assets
        .filter(asset => asset.state === 'uploaded')
        .map(asset => ({ name: asset.name, browser_download_url: asset.browser_download_url })),
    }))
    .sort((a, b) => a.tag_name.localeCompare(b.tag_name, 'en'));
  const content = Buffer.from(JSON.stringify(feed, null, 2) + '\n').toString('base64');

  try {
    await github.rest.git.getRef({ ...repo, ref: `heads/${branch}` });
  } catch (error) {
    if (error.status !== 404) throw error;
    await github.rest.git.createRef({ ...repo, ref: `refs/heads/${branch}`, sha: context.sha });
  }

  let existing;
  try {
    existing = (await github.rest.repos.getContent({ ...repo, path, ref: branch })).data;
  } catch (error) {
    if (error.status !== 404) throw error;
  }
  if (existing && existing.content.replace(/\s/g, '') === content) {
    core.info('Update feed is already current.');
    return;
  }

  await github.rest.repos.createOrUpdateFileContents({
    ...repo, path, branch, content,
    message: 'Update public release feed',
    ...(existing ? { sha: existing.sha } : {}),
  });
  core.info(`Published ${feed.length} releases to ${branch}/${path}.`);
};
