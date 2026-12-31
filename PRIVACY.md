# Privacy Policy — CampusRelay Client

Last updated: 2026-12-31

CampusRelay Client is an open-source Windows desktop application that displays school notifications on classroom computers. It connects to a CampusRelay server chosen by the school or the person setting up the device. This policy describes what the Client stores, sends, and receives. It does not describe the independent practices of the CampusRelay server or of third-party services.

## Service model

The Client is a self-hosted-service client. The CampusRelay project does not operate a central account, analytics, or telemetry service for the Client. Setup information, notifications, and diagnostic reports are sent only to the server address configured in the Client. That server is operated by the school or by the service provider chosen by the school. The project maintainers receive this information only if they also operate the chosen server.

## Information the Client processes

### Device setup and identity

When the user enters an enrollment code and class name, the Client sends them to the configured server. The server returns a device ID, serial number, and device credential. The Client stores the server address, device ID, serial number, device credential, school name, school address, and class name in `%AppData%\CampusRelay\client-settings.json` so that it can reconnect after a restart.

### Notifications

The Client receives school notifications (title, body, sender name, priority, duration, timestamps, and confirmation requirement) from the configured server and sends delivery acknowledgements and user confirmations back to that server. Received notifications are also stored locally in `%LocalAppData%\CampusRelay\message-history.json` so that the user can review them in the Client.

### Diagnostic reports and logs

The Client maintains local logs in `%LocalAppData%\CampusRelay\logs`. While connected, it sends a diagnostic report to the configured server when it connects, when a class-configuration submission succeeds or fails, periodically at most once every five minutes, and when the user chooses manual upload. A report contains the Client version and up to about 48,000 characters from the recent log. Logs can include the device ID, server address, school and class names, connection events, message identifiers, notification titles, sender names, and raw WebSocket notification payloads, which may include notification content. Diagnostic reports are stored on the configured server and can be viewed by administrators of that server.

### Software updates

The Client checks GitHub Releases for updates at startup and when the user requests an update check. Update packages are downloaded from the project download center, GitHub, or the third-party mirror services listed on the download page. Those services receive standard network request information such as IP address, user agent, and the requested version, but the updater does not send notification content or school information to them.

### No analytics or advertising

The current release does not include third-party analytics, advertising, crash reporting to the project maintainers, or a separate telemetry service. It does not collect screen, camera, microphone, keystroke, or location data.

## Storage, retention, and removal

Local settings, message history, downloaded update packages, and logs remain on the computer until the user, the Windows profile, or the school administrator removes them. The local logs can be cleared from the Client. The diagnostic report stored on the server is maintained by the server operator; the Client does not control its retention. The Client version described here keeps one diagnostic report per device and overwrites it on the next upload.

To remove the Client, close it, delete its program folder, and optionally delete the local data folders `%AppData%\CampusRelay` and `%LocalAppData%\CampusRelay`. To request removal of information held by the configured server, contact that server's school administrator or service provider.

## Security

The device credential is kept in the local settings file. Anyone who can read that Windows user profile or its files can read the credential. Users should protect their Windows account and report a suspected credential compromise to the school administrator so that the device can be removed or re-enrolled. The Client should be connected to a trusted HTTPS server.

## Changes and contact

This policy may be updated when the Client changes. The date at the top identifies the current version. Questions or requests can be sent to the project maintainer, Orlyn, at [ouyangr317@gmail.com](mailto:ouyangr317@gmail.com), or through the public [issue tracker](https://github.com/CampusRelay/CampusRelayClient/issues).
