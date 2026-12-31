# Code signing with SignPath

Releases are signed by [SignPath Foundation](https://signpath.org), which gives free certificates to open-source projects. The certificate is issued to SignPath Foundation, so Windows shows **SignPath Foundation** as the publisher.

The release workflow ([`.github/workflows/release.yml`](../.github/workflows/release.yml)) signs in two rounds:

1. **app-files**: `ATSEncoder.exe`, `ATSEncoder.dll` and `AtsEncoder.Core.dll`, before they are packed into the installer.
2. **installer**: `ATS-Encoder-Setup-<version>.exe`.

FFmpeg, LibVLC and the .NET runtime are not sent for signing. SignPath Foundation allows unsigned upstream open-source files inside a signed package.

Each round waits for a maintainer to approve the signing request in SignPath, so a release needs two approvals.

## One-time setup

1. **Apply** at https://signpath.org/apply. The project must already have a public release, so publish an unsigned one first (run the workflow without the variables below).
2. Turn on **two-factor authentication** for every maintainer, on both GitHub and SignPath.
3. In SignPath, once the project is accepted:
   - Add the predefined trusted build system **GitHub.com** and link it to the project.
   - Create two **artifact configurations** with the slugs `app-files` and `installer`, using the XML files in [`artifact-configurations/`](artifact-configurations/).
   - Note the **organization ID**, the **project slug** and the **signing policy slug**.
   - Create an **API token** for a user who can submit signing requests.
4. In GitHub, go to **Settings → Secrets and variables → Actions**:
   - Secret `SIGNPATH_API_TOKEN`: the API token.
   - Variables `SIGNPATH_ORGANIZATION_ID`, `SIGNPATH_PROJECT_SLUG`, `SIGNPATH_SIGNING_POLICY_SLUG`.

Once `SIGNPATH_ORGANIZATION_ID` is set, every release is signed.

## Making a release

1. Set the version in `src/Directory.Build.props` and add its notes to `src/release-notes.json`.
2. Push a tag with the same version: `git tag v2.0.1` then `git push origin v2.0.1`.
3. Approve the two signing requests in SignPath when they appear.
4. Check the draft release on GitHub and publish it.
5. Update `version` and `released` in [`update.json`](../update.json) so the app's update check sees the new version.
