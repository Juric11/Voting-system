# STI Election web app

This is the browser based version of the STI Election app. It keeps the existing SQL Server schema and repository and serves the interface on port `5081`.

## Run from VS Code

1. Open the workspace folder or the `StiElection.Web` folder in VS Code and install the C# extension if prompted.
2. In **Run and Debug**, select **Run STI Voting System** and press **F5**. The debugger uses a free local port and opens the resulting address in your browser. The app already running on port `5081` can stay open.
3. If this is the first administrator, open `/setup` and create an administrator ID and a password of at least 12 characters.

For the original LAN profile, open the web project folder in a terminal and run `dotnet run --launch-profile StiElection.Web` when port `5081` is available. The LAN profile listens on all IPv4 network interfaces.

## Access from other computers on your local network

1. Run the web app on the computer that can connect to the configured SQL Server.
2. Find that computer's IPv4 address with `ipconfig` (look under the active Wi-Fi or Ethernet adapter).
3. If Windows Firewall blocks access, open PowerShell as Administrator and allow port `5081` on private networks from the local subnet:

   ```powershell
   New-NetFirewallRule -DisplayName "STI Election Web (LAN)" -Direction Inbound -Action Allow -Protocol TCP -LocalPort 5081 -Profile Private -RemoteAddress LocalSubnet
   ```

4. On each other computer connected to the same network, open `http://<server-ipv4-address>:5081` in a browser (for example, `http://192.168.1.25:5081`).

Only the computer running the web app needs access to SQL Server; client computers connect to the web app in their browsers. This setup uses HTTP, so use it only on a trusted private network and do not expose port `5081` to the public internet.

If you have lost an existing administrator password, run `dotnet run --project .\StiElection.Web\StiElection.Web.csproj -- --reset-admin-password` from the repository root. The command prompts for the administrator ID and new password in the terminal and updates only an active account in the configured database. Verify the database configuration before running it.

To import `voters.tsv` into an existing database, run `dotnet run --project .\StiElection.Web\StiElection.Web.csproj -- --import-voters` from the repository root. Existing student IDs are skipped, and PINs are hashed before they are stored.

To validate Excel rosters before importing, run:

```powershell
dotnet run --project .\StiElection.Web\StiElection.Web.csproj -- --validate-roster "C:\path\roster.xls" "C:\path\roster.xlsx"
```

Each sheet needs headers on its first row. Include Student ID, Name, and Program or Level. Format student IDs as text so Excel preserves their leading zeros. The command also supports numeric IDs with a zero-padding format such as `000000`. It reports duplicate rows and conflicts across all supplied files and returns exit code 1 for validation errors. It runs without a database connection and does not import records.

After validation, use the same command with `--import-roster` to write the workbook rows to the configured database. Voting must be closed with no ballots recorded. Include **Grade Level**, **Section**, and **SHS Strand** where available. The importer keeps matching records, fills missing roster details, and stops without importing if workbook rows conflict with the database. Restart the web app after a command-line import to refresh the voter list.

To import from the dashboard, go to **Admin → Voters → Import voters from Excel**, select one or more `.xls` or `.xlsx` files, and select **Import voters**. The voter list refreshes after a successful upload, and the same validation and import rules apply.

The existing ballot allows abstentions. A student who leaves a position blank can review that choice before submitting.

## Database

The web project reads the parent project's `appsettings.json` and `voters.tsv`, and links the existing SQL repository source. Configure SQL Server using the same instructions in `../Database/README.md` before starting. The SQL schema must already be installed. Do not commit real credentials.

Students enter a six-digit voting code. Use **Admin → Voters → Generate codes** to issue codes before or during an election. Opening also issues any missing codes. Download unused codes from the same page and distribute them privately. **Reissue code** takes a student ID and revokes the previous code and its active sessions. Used codes are excluded from the download.

For an election with separate SHS and college ballots, select **SHS and College only** under **Who can vote**. Add positions with the **SHS** or **COLLEGE** voting group under **Candidates → Manage ballot positions**. Both groups can have a President. The admin list distinguishes them as **SHS President** and **College President**, and each ballot displays its own **President**. JHS and shared school positions are excluded from this election.

An upgraded election needs six-digit codes for students who have yet to vote. Choose **Generate codes** after applying the database update. Old four-digit codes cannot sign in. Previously recorded participation and ballots remain valid. Codes are encrypted in SQL Server with a separate keyed lookup. For a shared or non-Windows deployment, configure the same `STIELECTION_VOTING_CODE_KEY` on every app instance as a base64-encoded random 32-byte secret. On Windows without that variable, the app creates a key in the running account's local application data folder. Keep the key private and back it up securely so already-issued codes remain usable after restoring the app.

The administrator console includes the live dashboard, candidate and voter management, election settings, voting controls, and archived results. The design adapts to mobile screens and honors reduced-motion preferences.

Open **Archive** from the Workspace and choose **New election** to create another election. Saving closes voting for the current election and archives it in the same transaction. The new election starts in Draft, and student year levels remain unchanged.

Use **Settings → Start new round** to repeat the current election with the same candidates, voter roster, and settings. The app archives the previous round and creates a draft with the next round number, zero ballots, and a separate set of voting codes when opened.

To release final results, open **Archive** in the Workspace and choose **Publish results** on the archived election. Share the published results link with students. **Export CSV** is available to signed-in administrators after publication and contains aggregate counts only.

In **Candidates → Manage ballot positions**, add or edit a position and choose its voting group. A school-wide position appears on both basic education ballots. A position assigned to one grade or strand appears only on that group's ballot. College positions remain separate.

Choose **Who can vote** when creating the next election or in **Settings** while editing an unused, closed election. This choice limits the overall voter roster. Each position's voting group further limits which positions those students can see. Existing elections default to **All eligible students**.

To create a club election, open **New election** and enter a name containing “Club,” such as **English Club**. The app applies the club officer template automatically. The new election starts in Draft with officer positions and no candidates. The template defaults to JHS and SHS, with grade-level representatives for the selected grades. Business Manager allows up to three selections.
