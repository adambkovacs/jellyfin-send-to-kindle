# Books to Kindle for Jellyfin

<a href="docs/assets/reading-jacket-v2-still.svg" title="Open the still illustration">
<picture>
  <source media="(prefers-reduced-motion: reduce)" srcset="docs/assets/reading-jacket-v2-still.svg">
  <img src="docs/assets/reading-jacket-v3.svg" alt="A vermilion book and an e-reader share the same engraving">
</picture>
</a>

Send EPUB and PDF books from Jellyfin Web through your own mail provider. An optional self-hosted backend adds **Books → Upload books** and **Trash**. Review detected metadata, correct it if needed, and open the Book once Jellyfin indexes it.

[Install on Jellyfin 12.4](#install) · [Releases](https://github.com/adambkovacs/jellyfin-send-to-kindle/releases) · [Set Kindle access](#kindle-access) · [Project site](https://adambkovacs.github.io/jellyfin-send-to-kindle/) · [Delivery API](docs/delivery-v1.md)

## Fill in missing EPUB credits before sending

An EPUB can reach your Kindle with a blank author or description. Books to Kindle can fill those fields on the copy you send. A verified ISBN match can also supply a missing title, publisher or subject.

<a href="docs/assets/edition-proof-v2-still.svg" title="Open the still illustration">
<picture>
  <source media="(prefers-reduced-motion: reduce)" srcset="docs/assets/edition-proof-v2-still.svg">
  <img src="docs/assets/edition-proof-v2.svg" alt="A library EPUB's ISBN goes to Google Books, and the matching record supplies the outgoing copy's missing author credit">
</picture>
</a>

In **SMTP mail server** mode, open **Book metadata**, enable Google Books lookup, and enter your Google Books API key. The plugin sends the ISBN to Google Books and checks the result against the title or author in the EPUB. It keeps existing credits and sends the original if it cannot confirm a single match. Your library file stays intact, and PDFs go through as supplied.

Enable **Also search by title and author** to let Jellyfin send those two fields to Google Books when the ISBN lookup leaves gaps. For example, a matching print record can supply a missing description for the Kindle copy while the EPUB keeps its own identifiers. The additional search is off by default.

<details>
<summary>What did the Jev book identification trial show?</summary>

TypeSafe Jev identified the book in a PDF from its title and author. A direct catalog check confirmed the match. The PDF also listed ISBNs for the hardcover and EPUB. Those identifiers belong to those editions. Jev was part of this trial. The plugin uses Google Books for EPUB enrichment.

</details>

## Install

Version 2.3.0.0 targets Jellyfin Server 12.4.0 with Jellyfin Web. In **Dashboard → Plugins → Repositories**, add both catalog URLs.

```text
https://www.iamparadox.dev/jellyfin/plugins/manifest.json
https://adambkovacs.github.io/jellyfin-send-to-kindle/manifest.json
```

1. Install **File Transformation 3.0.3.0** and **Books to Kindle 2.3.0.0**. Restart Jellyfin. [File Transformation release](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation/releases/tag/3.0.3.0)
2. Open **Dashboard → Plugins → My Plugins → Books to Kindle**. Choose **SMTP mail server**, enter your provider's SMTP settings, and add a label and Send-to-Kindle address for each device. Save the settings and select **Test saved connection**.
3. Add your sender to Amazon's **Approved Personal Document Email List** for each Kindle. [Amazon sender approval](https://digprjsurvey.amazon.com/csad/help/node/GX9XLEVV8G4DB28H)
4. Sign in to Jellyfin Web with an account that can download the book and send to the Kindle. Open the book, select **Send to Kindle**, choose a device, and select **Send**.

<details>
<summary>View the SMTP settings</summary>

![Books to Kindle dashboard with SMTP settings, recipients and optional metadata](docs/assets/admin-settings.png)

</details>

### Upgrade, install manually or roll back

Version 2 has its own plugin ID. Before switching from v1 or upstream, back up your plugin settings privately and finish or reconcile pending sends. Uninstall the previous version and restart Jellyfin because both versions use the same Web action and routes.

Enter SMTP settings and devices in the new dashboard. If you use an external delivery service, keep its job store and set the service URL, token and identity-header name for version 2 before switching.

For a manual install, download the Books to Kindle ZIP and the File Transformation ZIP for Jellyfin 12.4. Stop Jellyfin, extract each ZIP into a separate versioned folder in the plugins directory, then start Jellyfin.

To roll back, uninstall version 2 and restart. Restore the previous version and its settings if needed. [Jellyfin plugin guide](https://jellyfin.org/docs/general/server/plugins/)

## Upload and manage books

Set up the [Books backend](backend/README.md) on a private HTTPS endpoint. Mount the same Books storage read-only in Jellyfin and read-write in the backend. Initialize a new Books library with one book and run a Jellyfin library scan before enabling uploads.

In the plugin settings, select the **Books library**, enter the backend URL and upload key, and save. Select **Check saved storage mapping** to confirm that Jellyfin and the backend agree on the selected library and that the writer is ready. Give each account the upload and management permissions it needs in the backend. Keep the HTTPS origin and allowed client networks in the Jellyfin server settings described in the backend guide.

In Jellyfin Web, open the Books library and select **Upload books**. Choose an EPUB or PDF, check the preview and detected title and author, then correct or confirm the result if prompted. Exact duplicates reuse the existing copy. For potential duplicates, review the match before selecting **Keep both**. After indexing, use **Open book** to view the result.

Use **Trash** in the Books library to review and restore books. Use the built-in SMTP delivery mode with the reference backend. If you operate an external delivery worker, use a management backend that coordinates its Trash operations with that worker's source leases.

## Kindle access

In **SMTP mail server** mode, an administrator can choose who can use each device. In the plugin dashboard, open **Kindle recipients**, select accounts under **Jellyfin users** for the device, and save.

- Leave the list empty to allow Jellyfin administrators only.
- Select specific accounts to grant access to those accounts. Include your administrator account if you want to send to that Kindle.

Readers need permission to see and download the book. The chooser lists enabled Kindles they can use.

Version 2.0.0.0 restricts sending to Jellyfin administrators. **External delivery service** mode still requires a Jellyfin administrator and applies the service's access checks.

## Configure your mail provider

| Setting | Purelymail | Other SMTP providers |
| --- | --- | --- |
| Server | `smtp.purelymail.com` | Your provider's authenticated outgoing mail host |
| Connection | Port 465 with TLS, or 587 with STARTTLS | Your provider's port and TLS mode |
| Credentials | Full mailbox address and SMTP-scoped app password | SMTP username and password or app password |
| Sender | An address the mailbox can send from | An address the provider and Amazon approve |

The plugin uses outgoing mail. **Test saved connection** checks the connection and authentication without sending a book. Choose a provider that supports your installation's SMTP authentication. [Purelymail settings](https://support.purelymail.com/support/solutions/articles/159000430778-server-settings-imap-smtp-pop3-and-managesieve-protocols) · [Purelymail app passwords](https://purelymail.com/docs/twoFactorAuthentication)

## Sending and delivery status

Select **Send to Kindle** on the book page, then choose a device.

[![Send to Kindle button on a Jellyfin book page](docs/assets/book-action-detail.png)](docs/assets/book-action.png)

[![Kindle device and file format fields](docs/assets/chooser.png)](docs/assets/chooser.png)

Administrators manage recipient addresses and credentials in the dashboard. Disable a device to remove its label from the chooser.

Password and API key fields are write-only. Protect the Jellyfin data directory and its backups.

In SMTP mode, receipts stay on disk so retries can recover after a restart. Receipt storage grows with use.

To use **External delivery service** mode, set `KINDLE_DELIVERY_BASE_URL` and `KINDLE_DELIVERY_TOKEN` on the Jellyfin server. Select the mode in the plugin dashboard.

The service supplies devices, formats and job status. Configure metadata lookup, conversion and identification on the service. [Delivery API contract](docs/delivery-v1.md)

**Accepted by mail provider** confirms SMTP submission. Open the document in the Kindle library to verify delivery.

After a lost response, use **Retry** or **Check previous request** in the same browser tab to recover the same job. An independent tab has its own request history. If the earlier request is unavailable, verify delivery before sending again. An **unknown** status means the mail provider may have accepted the message. Check the receiving side before sending again.

## Troubleshooting

- If the button is missing, confirm File Transformation is active and refresh Jellyfin Web. Open a book you can download. In SMTP mode, check that you can use an enabled Kindle. In external delivery service mode, sign in as an administrator.
- If the connection test fails, check your provider's port and TLS settings, certificate trust, and whether you need an app password.
- If your mail provider accepted the message and the book is missing, check the Kindle address and attachment size. Confirm Amazon approved your sender and look for a rejection notice.

## Build

Install the .NET 10 SDK and run the build and tests.

```sh
dotnet build -c Release
dotnet test
```

## Upstream and license

Books to Kindle is a fork of vitorpy/jellyfin-send-to-kindle, based on upstream v1.0.0.5. Both projects use the GNU General Public License, version 3 or later. [Upstream repository](https://github.com/vitorpy/jellyfin-send-to-kindle) · [Upstream release](https://github.com/vitorpy/jellyfin-send-to-kindle/releases/tag/v1.0.0.5) · [License notice](LICENSE) · [Full GPL text](COPYING)

The November 2026 releases added Jellyfin 12.4 support, a device and format chooser, per-device access and retry handling. AI coding agents contributed most of the fork's development.

The website uses original generated artwork. [Website fonts and licenses](docs/assets/fonts/)
