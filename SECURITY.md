# Security policy

## Report a problem

Found a way to get in, or to do something you should not be able to do? **Please do not open a public issue.** [Report it privately](https://github.com/gwiersma/kobracharmer/security/advisories/new) instead. Only you and the maintainer can read that report.

Helpful to include:

- the version, and how you run it (Docker, Kubernetes, login type, reverse proxy)
- what somebody could do with it, and what they need for it, such as access to the network or an account
- the steps to repeat it

Remove your own passwords, tokens, certificates and addresses first.

This is a hobby project of one person, so there is no guaranteed response time. A confirmed problem is fixed in a new release, with a security advisory. You are named in it if you like.

Please test on your own installation only, and mind that a printer moves and gets hot.

## Supported versions

Only the [latest release](https://github.com/gwiersma/kobracharmer/releases/latest) gets security fixes. How the images are scanned and rebuilt is described in [Security updates](docs/security.md).

## What counts

For example:

- getting past the login, or using the API or the camera without a key
- reading passwords, keys, tokens or files that the app should keep to itself
- a file, a name or a message from the printer that makes the app or the slicer run code

Known and not a vulnerability by itself:

- **The login type `none`** lets everybody on the network in. Every page warns about it.
- **Whoever can log in controls the printer.** There are no separate rights per user.
- **The app is meant for your own network.** Do not put it on the internet without a login and HTTPS.

Is the problem in the printer's firmware, OrcaSlicer or another project? Report it there. If the app makes it worse, we would like to know as well.
