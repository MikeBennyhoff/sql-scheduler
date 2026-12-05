# What's new

## 0.2.15

**New**
- **Settings > Accounts:** store a Windows account (user name and password kept encrypted) and test that the
  scheduler can use it and that SQL Server accepts it. Testing against a server needs the password typed again, and
  testing stops after three refused tries until 30 minutes have passed
  since the last one, so repeated attempts do not lock the domain account.
- CMD, PowerShell and Python jobs can **run as** a saved Windows account. Saving such a job needs that account's
  password. The job's output says which account ran it.
- A connection can sign in with a saved Windows account (Test and T-SQL jobs). Test run and the syntax check work with
  it, and a new connection starts on **Windows account** when one is saved. Replacing a saved account means saving its
  connections again, and a connection or job saved at the same moment with the old password is refused.
- **Important:** anyone who can edit jobs can use every saved account, even without its password, and anyone who can use
  the web page or edit jobs can run SQL as an account saved on a connection. The password asked on the job and
  connection pages stops mistakes, not a determined job author.
- The user name can be typed as `DOMAIN\name` or `name@domain.com`; the page shows both examples.
- The Jobs list marks a job whose saved Windows account is gone (**Account missing**).
- A failed **Test** of a connection or job says what to do, in plain words, before SQL Server's own message.
- Upgrading no longer asks for the service account's password.
- Setup warns before a change of service account, because saved passwords must then be typed again.
- Setup finishes only after the scheduler is seen running and the web page is listening.
- **What's new** link in the menu shows this list.

**Fixes**
- "SQL Scheduler" now shows up in Windows Search and on the desktop.
- The services start again after a restart, even when SQL Server is slow to start.
- Setup no longer fails when Windows is updating SQL Server. It tells you to wait, or waits for you.
- Setup can be run again with a different service account. The old account loses its database rights.
- Setup prints the web address it wrote, and the Start Menu link follows the chosen or kept address.
- An upgrade that keeps the account and program folder no longer registers the services again, even when a password is
  typed. Only the saved password is changed.
- Setup checks a typed password with Windows before it stops or changes anything.
- Registering the services again keeps what they wait for at startup (for example SQL Server). An upgrade keeps the
  restart-on-failure timings already set.
- Upgrading into a different program folder now asks for the service account's password, and a silent install with no
  password stops before the services are stopped, with a plain message.
- "Queue and run after" now runs the job again as soon as a long run ends (once, not a backlog), instead of skipping
  it. After a run that timed out or was cut off, the job waits for its normal schedule. The "already running" line is
  logged once per run, not every 15 seconds.
- Saved results of a renamed job are cleaned up after the job is deleted.

**Security**
- Setup is stricter about reusing an existing database: it also refuses one with extra members in the privileged
  database roles, write grants or triggers, unless you pass `-AdoptExistingDatabase`. When setup is run by a `sysadmin`, the
  databases it creates or accepts are given `sa` as their owner. An upgrade with the setup program checks only
  `Results`.

## 0.2.7

First signed release.
