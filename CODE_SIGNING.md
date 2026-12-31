# Code signing policy

CampusRelay Client is an open-source project. Its Windows releases are governed by this code signing policy.

**Free code signing provided by SignPath.io, certificate by SignPath Foundation.**

The certificate is issued to SignPath Foundation, so Windows may display SignPath Foundation as the publisher. Once the SignPath Foundation application is approved, releases will be built, approved, and signed under this policy.

## Scope

This policy covers the Windows executables and update helpers built from the public [CampusRelayClient repository](https://github.com/CampusRelay/CampusRelayClient), including `CampusRelayClient.App.exe`. Source code and build scripts are maintained in that repository. Third-party runtime components are not signed by this project and remain covered by their own signatures and licenses.

## Build and signing process

- Release candidates are built by the public GitHub Actions release workflow from a commit in this repository and must pass the project tests before publication.
- Signing is performed through SignPath.io. SignPath holds the signing private key in its HSM; project members never export or store that private key.
- Every signing request requires manual approval by the project approver listed below. Automatic merges and pull requests from untrusted forks do not have signing authority.
- Only artifacts produced by the release workflow from this repository may be submitted for signing. The signed files are the exact files published in the release.
- The download center publishes the SHA-256 digest of each update package. Users can additionally inspect the Authenticode signature of the downloaded executable with Windows tools.

## Roles and access

- **Committer and reviewer:** [Orlyn (@Orlyn0123)](https://github.com/Orlyn0123), repository owner.
- **Signing approver:** [Orlyn (@Orlyn0123)](https://github.com/Orlyn0123), repository owner.

Multi-factor authentication is required for repository and SignPath access. Access is limited to the people who need to build, review, or approve a release.

## Privacy and reporting

The Client's data practices are described in the [Privacy Policy](PRIVACY.md). Security reports and policy questions can be sent privately to [ouyangr317@gmail.com](mailto:ouyangr317@gmail.com) or raised through the [issue tracker](https://github.com/CampusRelay/CampusRelayClient/issues).
