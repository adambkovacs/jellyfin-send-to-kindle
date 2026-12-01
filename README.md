# Books to Kindle for Jellyfin

Send EPUB and PDF books from **Jellyfin Web** to your Kindle through your own mail provider. Choose who can send to each device. An optional self-hosted backend adds reviewed uploads, duplicate checks, Trash, and Restore.

[Install](#install) · [Kindle access](#kindle-access) · [Uploads and Trash](#upload-and-manage-books) · [Troubleshooting](#troubleshooting) · [Project site](https://adambkovacs.github.io/jellyfin-send-to-kindle/)

<a href="docs/assets/reading-jacket-v2-still.svg" title="Open the still illustration">
<picture>
  <source media="(prefers-reduced-motion: reduce)" srcset="docs/assets/reading-jacket-v2-still.svg">
  <img src="docs/assets/reading-jacket-v3.svg" alt="A vermilion book and an e-reader share the same engraving">
</picture>
</a>

## Install

Use **Jellyfin Server 12.4.0** with Jellyfin Web. Add both catalog URLs under **Dashboard → Plugins → Repositories**.

```text
https://www.iamparadox.dev/jellyfin/plugins/manifest.json
https://adambkovacs.github.io/jellyfin-send-to-kindle/manifest.json
```

1. Install [File Transformation 3.0.3.0](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation/releases/tag/3.0.3.0) and [the latest Books to Kindle release](https://github.com/adambkovacs/jellyfin-send-to-kindle/releases/latest). Restart Jellyfin.
2. Open **Dashboard → Plugins → My Plugins → Books to Kindle**. Choose **SMTP mail server**. Enter your SMTP settings and a label and Send-to-Kindle address for each device. Save and select **Test saved connection**.
3. Add the sender to Amazon's **Approved Personal Document Email List** for each Kindle. [Amazon's instructions](https://digprjsurvey.amazon.com/csad/help/node/GX9XLEVV8G4DB28H)

<details>
<summary>SMTP settings and screenshot</summary>

| Setting | Purelymail | Other providers |
| --- | --- | --- |
| Server | `smtp.purelymail.com` | Your provider's outgoing mail server |
| Connection | 465 with TLS or 587 with STARTTLS | Your provider's port and TLS mode |
| Credentials | Full mailbox address and SMTP-scoped app password | SMTP username and password or app password |
| Sender | An address your mailbox can send from | An address your provider and Amazon approve |

**Test saved connection** checks SMTP authentication without sending a book. The dashboard keeps password and API key fields write-only. Protect the Jellyfin data directory and its backups.

[Purelymail server settings](https://support.purelymail.com/support/solutions/articles/159000430778-server-settings-imap-smtp-pop3-and-managesieve-protocols) · [App passwords](https://purelymail.com/docs/twoFactorAuthentication)

![Books to Kindle dashboard with SMTP settings, recipients and optional metadata](docs/assets/admin-settings.png)

</details>

<details>
<summary>Upgrade from v1, install manually, or roll back</summary>

Version 2 uses a different plugin ID. Back up your settings privately and settle pending sends. Uninstall v1 or the upstream plugin before installing v2 because they share Web actions and routes. Enter your SMTP settings and devices again. If you use an external service, retain its job store and configure its URL, token, and identity-header name.

For a manual install, stop Jellyfin and extract the Books to Kindle and File Transformation ZIPs into separate versioned folders in the plugins directory. Start Jellyfin. To roll back, uninstall v2, restart, and restore the previous plugin and settings if needed. [Jellyfin plugin guide](https://jellyfin.org/docs/general/server/plugins/)

</details>

## Sending and delivery status

Open a book you can download in Jellyfin Web. Select **Send to Kindle**, choose a device, and select **Send**.

[![Send to Kindle button on a Jellyfin book page](docs/assets/book-action-detail.png)](docs/assets/book-action.png)

[![Kindle device and file format fields](docs/assets/chooser.png)](docs/assets/chooser.png)

**Accepted by mail provider** confirms SMTP submission. Open the document on your Kindle to verify delivery. After a lost response, use **Retry** or **Check previous request** in the same tab. A different tab has its own history. If the job is unavailable or **unknown**, check Kindle before sending again.

## Kindle access

In SMTP mode, open **Kindle recipients** in the plugin dashboard. Choose **Jellyfin users** for each device.

- Leave the list empty for administrator-only access.
- Select accounts to grant access. Include your administrator account if you want it to use that Kindle.
- Each account also needs permission to see and download the book.

## Upload and manage books

The optional [self-hosted Books backend](backend/README.md) adds **Upload books** and **Trash** to Jellyfin Web.

1. Follow the backend guide to set up private HTTPS, storage, and account grants. Jellyfin reads the Books mount and the backend writes to it. Scan a new Books library with one seed book before enabling uploads.
2. In the plugin settings, select your **Books library** and enter the backend URL and upload key. Save and run **Check saved storage mapping**.
3. Open **Books → Upload books**. Review the preview, title, and author. Exact duplicates reuse the existing copy. For possible duplicates, check the match before choosing **Keep both**. Use **Open book** after indexing.

Open **Trash** to review and restore books. Pair the reference backend with built-in SMTP. A separate delivery worker needs a management backend that coordinates Trash with the worker's source leases.

## Fill in missing EPUB metadata

<a href="docs/assets/edition-proof-v2-still.svg" title="Open the still illustration">
<picture>
  <source media="(prefers-reduced-motion: reduce)" srcset="docs/assets/edition-proof-v2-still.svg">
  <img src="docs/assets/edition-proof-v2.svg" alt="A library EPUB's ISBN goes to Google Books, and the matching record supplies the outgoing copy's missing author credit">
</picture>
</a>

In SMTP mode, select **Look up metadata with Google Books** under **Book metadata**. Enter your API key. The plugin verifies an ISBN result against the EPUB's title or author. It fills missing fields on the outgoing EPUB and preserves the library file and its existing credits. PDFs go through as supplied.

**Also search by title and author** is off by default. Enable it to let Google Books fill gaps when ISBN lookup falls short. A matching print edition can supply a description while the EPUB keeps its identifiers.

<details>
<summary>What did the Jev identification trial show?</summary>

TypeSafe Jev identified a PDF from its title and author. A catalog check confirmed the match and showed that the PDF listed identifiers for other editions. The released plugin uses Google Books for EPUB metadata.

</details>

## Troubleshooting

| Symptom | What to check |
| --- | --- |
| Missing Send to Kindle button | Confirm File Transformation is active, refresh Jellyfin Web, and open a book you can download. Check access to an enabled Kindle. External service mode requires a Jellyfin administrator. |
| SMTP connection test fails | Check the port, TLS mode, certificate trust, and app password requirements. |
| Mail accepted, book missing | Check the Kindle address, attachment size, Amazon sender approval, and rejection notices. |

## External delivery

For **External delivery service**, set `KINDLE_DELIVERY_BASE_URL` and `KINDLE_DELIVERY_TOKEN` on the Jellyfin server and select that mode. It requires a Jellyfin administrator. The service checks access and supplies devices, formats, and job status. Configure metadata and conversion there. [Delivery API contract](docs/delivery-v1.md)

SMTP receipts persist on disk for crash recovery and grow with use.

## Build

Use the .NET 10 SDK to build and test.

```sh
dotnet build -c Release
dotnet test
```

## Upstream and license

Books to Kindle builds on [vitorpy's Send to Kindle v1.0.0.5](https://github.com/vitorpy/jellyfin-send-to-kindle/releases/tag/v1.0.0.5). Both projects use [GPL-3.0-or-later](LICENSE). [Full license text](COPYING)

AI coding agents contributed most of the fork's development. The project site uses original generated artwork and [openly licensed fonts](docs/assets/fonts/).
