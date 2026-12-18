const { test } = require('node:test');
const assert = require('node:assert/strict');
const publish = require('./publish-update-feed.cjs');

function fixture({ exists = false, unchanged = false } = {}) {
  const feed = [{ tag_name: 'cli-v1.0.0', prerelease: false, html_url: 'release', assets: [{ name: 'cli.zip', browser_download_url: 'download' }] }];
  const content = Buffer.from(JSON.stringify(feed, null, 2) + '\n').toString('base64');
  const calls = [];
  const missing = () => { throw Object.assign(new Error('Not found'), { status: 404 }); };
  const github = {
    paginate: async (method, params) => {
      assert.equal(params.per_page, 100);
      return [
        { ...feed[0], assets: [{ ...feed[0].assets[0], state: 'uploaded' }, { name: 'pending.zip', state: 'new' }] },
        { ...feed[0], tag_name: 'desktop-v2.0.0', draft: true },
        { ...feed[0], tag_name: 'agent-v1.0.0' },
      ];
    },
    rest: {
      git: {
        getRef: async () => exists ? {} : missing(),
        createRef: async params => calls.push(['branch', params]),
      },
      repos: {
        listReleases() {},
        getContent: async () => exists ? { data: { sha: 'old-sha', content: unchanged ? content : 'W10=' } } : missing(),
        createOrUpdateFileContents: async params => calls.push(['write', params]),
      },
    },
  };
  return { github, context: { repo: { owner: 'owner', repo: 'repo' }, sha: 'commit' }, core: { info() {} }, calls, feed };
}

test('initial publication creates branch and filters drafts, other components and pending assets', async () => {
  const f = fixture();
  await publish(f);
  assert.equal(f.calls[0][0], 'branch');
  assert.equal(f.calls[0][1].ref, 'refs/heads/update-feed');
  assert.equal(f.calls[1][1].branch, 'update-feed');
  assert.deepEqual(JSON.parse(Buffer.from(f.calls[1][1].content, 'base64')), f.feed);
});

test('refresh uses existing file SHA', async () => {
  const f = fixture({ exists: true });
  await publish(f);
  assert.equal(f.calls.length, 1);
  assert.equal(f.calls[0][1].sha, 'old-sha');
});

test('unchanged feed does not create a commit', async () => {
  const f = fixture({ exists: true, unchanged: true });
  await publish(f);
  assert.deepEqual(f.calls, []);
});
