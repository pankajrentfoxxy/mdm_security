# Lost mode and software inventory test (human run)

Proves on real hardware what automated tests cannot: the banner on a real desktop, and the Windows location service answering an agent
that runs as LocalSystem. **Use a spare laptop, never your own** (it installs the MSI). A VM can prove the banner, but usually has no position.

Prerequisites: the agent from this release installed and reporting (`staging-test-laptop.md`); the tenant on the Recover plan; two people,
one Security Admin and one Security Approver.

| # | Step | Expected |
|---|---|---|
| 1 | Before switching anything on, request *Turn on Lost mode* for the laptop | Refused: location is not enabled for the organisation. |
| 2 | *Organisation* → switch on *Allow location in Lost mode* and *Collect the list of installed software* | Both show "on"; the audit log has the change. |
| 3 | Wait for the next report (about 10 minutes) and open the device's *Software* tab | The list matches *Installed apps* for programs installed for all users. No per-user programs. |
| 4 | Windows Settings → Privacy → Location: **on**. Request Lost mode; try to approve it as the requester | Not possible for the same person. |
| 5 | Approve as the second person while someone is signed in to the laptop | Banner on screen naming your organisation. It takes no keyboard focus and can be moved between the edges, but not closed. |
| 6 | Device page → *Lost mode* → *Show positions* | One position, plausible for the place. *Audit log* shows who viewed it. |
| 7 | End the banner's process in Task Manager | It returns within about a minute. |
| 8 | Restart the laptop and sign in | The banner returns without any action in the console. |
| 9 | Connect an external screen, change the scaling, go full screen | The banner stays readable and does not block work. |
| 10 | Sign out and wait 15 minutes | Positions continue (nobody is signed in to see a banner). |
| 11 | Windows Settings → Location: **off**; *Locate now* | Console: "Location is switched off in Windows on this laptop". The agent did not switch it on. |
| 12 | *Turn off* | Banner gone within a minute of the laptop being online. No new positions. |
| 13 | Switch *Collect the list of installed software* off | The *Software* tab is empty. |

If step 6 gives no position although location is on, Windows is refusing a LocalSystem service. Record the status shown in the console:
the reading then has to move to the session host that shows the banner. Do not work around it by changing Windows privacy settings.

Record tester, date, model, Windows build and a screenshot of each step in `docs/evidence/t1/`.
