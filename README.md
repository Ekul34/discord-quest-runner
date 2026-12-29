# Discord Quest Runner

A Windows tray app that accepts and completes Discord quests. You claim the rewards yourself in Discord.

> [!CAUTION]
> Automating quests breaks Discord's terms. Discord has been suspending quest access for it since August 2026, and can mark your account standing. Use it at your own risk.

![The app with six quests waiting to run](docs/quests.png)

## Download

Get `DiscordQuestRunner.exe` from the [latest release](https://github.com/Ekul34/discord-quest-runner/releases/latest). There is nothing to install: keep it in any folder and open it.

- It needs 64-bit Windows and the classic Discord app.
- The app is not signed, so Windows may say it protected your PC. To open it anyway, click **More info**, then **Run anyway**.

## Using it

1. Run the app and press **Start**.
2. The first time, Discord opens a page in your browser. If you are signed in to Discord there, it signs the app in for you. Allow it if your browser asks. If not, a Discord window opens for you to sign in. You only do this once.
3. When a quest finishes you get a notification. Claim it in your own Discord.

Closing the window keeps the app in the tray. Click a quest to open the Quests page in Discord.

A part-done quest is finished first, then the rest run quickest first. One that would otherwise end before its turn goes to the front. You are warned once a day about rewards that expire within 3 days.

In **Settings** you can:

- include quests that do not give orbs
- check for new quests every hour
- pause while you play a real game (on by default)
- open the app in the tray when Windows starts
- sign the app out of Discord, which also deletes its sign-in from your PC. To use a different account, switch to it in your browser before you press **Start** again

<img src="docs/settings.png" alt="The Settings panel" width="600">

## How it works

The app opens a second, hidden session of the classic Discord app, with its own sign-in. Your own Discord is not restarted, and can be the classic app or Phoenix.

- The hidden session is only open while quests run or the list is on screen, and closes with the app.
- While it is open it has a debugging port on this PC, with a new number each time. Another program on this PC could use it.
- The classic Discord app must be installed. This stops working if Discord removes it or stops letting it connect.

The hidden session's sign-in is in `%LocalAppData%\DiscordQuestRunner`. Settings and the log are in `%AppData%\DiscordQuestRunner`.

## When something goes wrong

- **Discord does not answer, or refuses to start a quest:** other quests run meanwhile, and the refused one is tried again later, three times at most.
- **Captcha:** the hidden Discord window is shown so you can solve it. Accepted quests keep running.
- **Quests are suspended on your account:** the app stops and says for how long.
- **A Discord update breaks the app:** it stops and names the part it could not find.

The PC is kept awake while a quest runs.

## What it does not do

- Claim rewards or solve captchas.
- Stream, activity, achievement or console-only quests. These show as "Do it yourself".

## Building

Needs a .NET SDK that can target .NET 10.

```
dotnet publish -c Release -o publish
```

This makes `publish\DiscordQuestRunner.exe`, a single file that runs on its own from any folder. If it is set to open when Windows starts and you move it, open it once from its new place to update that.

## Licence and credit

GPL-3.0. `Inject/engine.js` is derived from [CompleteDiscordQuest](https://gist.github.com/aamiaa/204cd9d42013ded9faf646fae7f89fbb) by aamiaa.
