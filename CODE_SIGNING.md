# Code signing policy

CampusRelay Client is an open-source project. This policy describes the current code-signing status of its Windows releases and how release artifacts are produced and verified.

## Current signing status

**CampusRelay Client is not currently code-signed.** An application to the SignPath Foundation free code signing program was not approved. CampusRelay releases do not currently use a SignPath Foundation certificate, SignPath.io signing, or SignPath Foundation as a publisher. Windows may therefore show an unknown publisher or SmartScreen warning when running the client.

The project may reapply to the SignPath Foundation program in the future or use a paid SignPath subscription. If code signing is enabled, this policy will be updated before any signed release is published.

## Scope

This policy covers the Windows executables and update helpers built from the public [CampusRelayClient repository](https://github.com/CampusRelay/CampusRelayClient), including `CampusRelayClient.App.exe`. Source code and build scripts are maintained in that repository. Third-party runtime components are not signed by this project and remain covered by their own signatures and licenses.

## Build and verification

- Release candidates are built by the public GitHub Actions release workflow from a commit in this repository and must pass the project tests before publication.
- Release artifacts are currently published unsigned. The download center publishes the SHA-256 digest of each update package, and users can verify downloaded files against the digest displayed on [download.orlyn.top](https://download.orlyn.top).
- Only artifacts produced by the public release workflow from this repository are published. If code signing is introduced in the future, this policy will describe the signer, approval process, and verification steps before any signed release is published.
- Because releases are unsigned, Windows may display a publisher warning. Download the client only from [download.orlyn.top](https://download.orlyn.top) or the official [GitHub Releases](https://github.com/CampusRelay/CampusRelayClient/releases).

## Roles and access

- **Committer and reviewer:** [Orlyn (@Orlyn0123)](https://github.com/Orlyn0123), repository owner.
- **Signing approver:** Not currently applicable — no code-signing certificates or SignPath credentials are active for this project.

Access to the repository and release workflow is limited to the people who need to build, review, or publish a release. Multi-factor authentication is required for repository access.

## Privacy and reporting

The Client's data practices are described in the [Privacy Policy](PRIVACY.md). Security reports and policy questions can be sent privately to [ouyangr317@gmail.com](mailto:ouyangr317@gmail.com) or raised through the [issue tracker](https://github.com/CampusRelay/CampusRelayClient/issues).
