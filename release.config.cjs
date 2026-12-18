const base = require('@camunda8/sdk-infra/configs/release.config.base.cjs');

// Tag-only releases (camunda/sdk-infra#157): nothing is committed to the release branch.
// semantic-release tags the commit the workflow tested and pushes only the tag and its
// note; prepare-release.sh stamps the .csproj version in the release workspace. Release
// notes live in GitHub Releases, so CHANGELOG.md is no longer updated.
module.exports = base._helpers.tagOnly({
  ...base,
  plugins: [
    ...base._helpers.plugins({ changelog: false }),
    [
      '@semantic-release/exec',
      {
        prepareCmd:
          'bash scripts/prepare-release.sh "${nextRelease.version}"',
        publishCmd:
          'bash scripts/publish-nuget.sh',
      },
    ],
    [
      '@semantic-release/github',
      {
        assets: ['release-assets/*.nupkg', 'release-assets/*.snupkg'],
        successComment: false,
      },
    ],
  ],
});
