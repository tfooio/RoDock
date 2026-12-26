# Design drafts

Ideas only; nothing here is built. Ordered by what I would do first.

## 1. Find and stop the blue screens

**What Windows recorded.** On a PC where this was reported, every recorded blue screen is the same one: `0x1E` with `0xC000010A` (`STATUS_PROCESS_IS_TERMINATING`), and the crash address ends in the same digits (`b931f`) each time. So it is one repeatable fault, not random bad memory: kernel code touched a process that was already being killed and did not handle the error.

**Why RoDock is a suspect.** It force-kills clients (`Supervisor.CloseClients`), and "Stop all" kills them all at the same moment. That fits the error, but it is not proof.

**What RoDock cannot be.** A normal app cannot blue-screen Windows alone. The fault is in Windows or in a driver that watches processes. Anti-cheat, antivirus and device-filter drivers are typical. The dump file should show which one.

**Step 1, get the name (needs admin, about 5 minutes).** In an admin terminal: `winget install Microsoft.WinDbg`, open the newest file in `C:\Windows\Minidump`, run `!analyze -v`, and read `MODULE_NAME` and `STACK_TEXT`.

**Step 2, a gentler close, if the stack shows a process being killed:**
- Close clients one at a time, with a short pause, instead of all at once.
- Kill only the client, not its process tree (`Kill()` instead of `Kill(true)`).
- Never kill a client that is younger than about 10 s or already exiting.
- Do not go back to a polite window close without care: it left a hidden tray copy that broke later launches (see the comment on `CloseClients`).

**Step 3, know next time.** Write "about to kill pid X" to disk with a flush and a full date before each kill. `trace.log` has times but no dates, and an unflushed line is lost in a blue screen. On the next start, compare it with Windows' last crash record and say so in the app.

## 2. One run owns its state

Three of the bugs fixed with this draft were the same mistake: a stopped run finished waiting for something and then wrote to an account it no longer owned. The fixes add checks after each wait, and the next new wait can forget one.

**Draft:** make each start create a `Run` object that holds the client ids, log, status and timers. The account only points at its current run, and the UI shows that run's state. A stopped run can write whatever it likes, because nobody is looking at it. The bug becomes impossible instead of guarded against.

Cost: most of `Supervisor.cs` (220 lines) and the live half of `Account.cs`.

## 3. When everyone drops, it isn't you

Today, if Roblox goes down with 10 accounts running, each one retries alone and all 10 pause after five failures. You come back to 10 stopped accounts, long after Roblox recovered.

**Draft:** if three or more accounts fail with the same error within a minute, treat it as an outage. Stop counting failures, pick one account as a scout, and let it retry every couple of minutes. When the scout gets in, bring the rest back one by one. Discord gets one message ("Roblox looks down, scouting") instead of 10.

It also means fewer kills and launches, which helps draft 1.

## 4. Say what you want, not which button

Start and Stop are commands. What people mean is "keep these four in this server until 11".

**Draft:** replace them with crews: a named group with a game, a server and optional hours. RoDock keeps comparing what is running with what you asked for and closes the gap. Start all, Resume after an update, and surviving a reboot stop being features and just follow from it.

First step: save "should be running" on each account. This also fixes the update problem listed as unsure in the PR.

## 5. A dashboard you don't look at

The dashboard is a page of numbers for an app whose job is to be ignored. Uptime showed 288% in a test and nobody had noticed.

**Draft:** turn it around. The main window is an inbox of things only you can settle: "alt_four: cookie expired. Log in again", "alt_two: banned from this game. Pick another". Each has one button. An empty inbox says "All 6 in game" and nothing else. The mini widget and the desktop buddies become the normal way to see the app; charts move one click away.

Risk: people like tiles. Try it as the start view and keep the dashboard as a tab.

## 6. Real drops become tests

The best comments in the code quote real logs ("285 first in 202 of 269 real cases"). That evidence was used once and is gone.

**Draft:** when a client drops, keep the last 200 log lines with user ids and server addresses removed, plus what RoDock decided. A "RoDock got this wrong" button saves the case as a file, and the self-checks replay every saved case. Each wrong decision becomes a permanent test without anyone writing one.
