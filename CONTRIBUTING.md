# Contributing

Thanks for helping. This page says what makes an issue or a pull request easy to judge, and so quick to merge. Please also read the [code of conduct](CODE_OF_CONDUCT.md).

## What matters most here

This app moves and heats a real machine, often with nobody next to it. So, in this order:

1. **Safe.** When the app is not sure, it does nothing and says why. An unknown printer state never starts a print.
2. **Measured, not guessed.** The printer's protocol is not documented. Say how you know something: a message you captured, a print you watched, another project's source.
3. **Honest to the user.** Show what the printer reports. Mark an estimate as an estimate. Never show "done" before the printer confirmed it.
4. **Simple.** The smallest change that solves the problem.

## Issues

- **Bug:** one problem per issue. The most useful parts are what you did, what you expected, what happened, and the log around that moment.
- **Idea:** describe the problem you have, not only the solution.
- **Another printer model:** reports from printers other than the Kobra S1 Max are very welcome, also when everything works.

**A security problem?** Do not open an issue; [report it privately](SECURITY.md).

**Remove private details first.** Logs and MQTT messages can contain your IP address, the printer's username and password, its certificate, device ID and camera token.

## Pull requests

For anything bigger than a small fix, open an issue first, so you don't do work that doesn't fit.

- Branch from `develop` and send the pull request to `develop`. `master` only gets releases.
- One subject per pull request. A clean-up along the way is a separate one.
- Keep to the style of the code around it. Comments say **why**, not what.
- No new dependency without a good reason in the description.
- Add or change the tests with the behaviour. A bug fix starts with a test that fails without it.
- Update the page in `docs/` when something changes for the user.
- You are responsible for all the code you send: you understand it, you tried it, and you may publish it under the [MIT license](LICENSE).

### What the description needs

- **What changes for the user,** in a sentence or two.
- **Why,** with a link to the issue.
- **How you tested it.** Say what ran on a real printer (model and firmware), what against the simulated one, and what you did not test. "Not tested on a printer" is a fine answer; leaving it out is not.
- **A picture** for a visible change: wide and phone size, light and dark.

### Changes that get a closer look

Starting, stopping and moving, heating and drying, the plate check, login and access, and anything that deletes files. For these, also describe what happens when the printer does not answer, answers late, or refuses.

### Reasons for a "no"

- It talks to the vendor's cloud, or needs an account.
- It gets around a safety feature of the printer.
- It contains code or keys taken from Anycubic's software.
- It makes the app harder to use for most people to help a few.

## Building and testing

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) and Python 3.

```sh
dotnet run                                        # the app
tests/run.sh           # all tests, as on a pull request; about a minute
```

The tests need no printer. Missing one of the tools? Run a part with `tests/run.sh dotnet`, `python` or `web`; the pull request runs them all.

| Part | What it guards |
| --- | --- |
| `dotnet` | the app, against a simulated printer. `SafetyTests` checks with random situations that a print never starts without a confirmed plate, a free printer and a connection, and that a strange report never hides a running print. It also lists every address that works without a login. |
| `web` | the pages: scripts that load, links and labels that lead somewhere, and texts that are translated |
| `python` | the slicer and the translation files |

A safety test that fails is telling you something. Do not relax it to get your change through; explain in the pull request why the rule should change.

The same tests run on every pull request, together with a security scan. Both must pass.

| Where | What |
| --- | --- |
| `src/Printers` | the connection to the printer, and its commands |
| `src/Queue` | the print queue: when a print may start |
| `src/HomeAssistant`, `src/Compatibility` | Home Assistant, and the APIs that slicers use |
| `src/Security` | login and access |
| `wwwroot` | the pages: plain HTML, CSS and JavaScript, without a build step |
| `tests` | tests, with the simulated printer |

## Texts and translations

The pages are written in English. `wwwroot/lang/<language>.json` holds the translations, with the English text as the key and `{0}`, `{1}` where a number or a name goes. `wwwroot/i18n.js` applies them.

- New or changed text? Write it in plain English and add it to **every** file in `wwwroot/lang`. A test fails when one is missing. Not sure of a language? Say so in the pull request.
- To see what is not translated: type `untranslated = new Set()` in the browser's console, use the page, and look at `untranslated`.
- A new language: add its file, and its name in `src/Web/Languages.cs`.
- Never read a text back from the page in code: it can be in another language.

## After you send it

This is done in spare time, so an answer can take a while. You may get questions or requests for changes. If a pull request is silent for a month, it can be closed; you can always reopen it.
