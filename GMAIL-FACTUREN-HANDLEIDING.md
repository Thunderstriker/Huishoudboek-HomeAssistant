# Authorize Gmail for Te betalen facturen

Use a **separate Gmail account just for bills**. You will copy invoices to it with Gmail’s **Forward** button. Huishoudboek reads the dedicated account, marks registered messages as read, and applies `Betaald` or `Paid` after you mark every bill from a message as paid. It does not need authorization for your main inbox.

## 1. Set up Gmail and Google Cloud

1. [Create a Gmail account](https://accounts.google.com/signup) for your bills, or use an empty account reserved for this purpose. Sign in to it and make a note of its exact `@gmail.com` address.
2. In [Google Cloud Console](https://console.cloud.google.com/), create a project, for example **Huishoudboek facturen**. Select the project and open [Gmail API](https://console.cloud.google.com/apis/library/gmail.googleapis.com). Click **Enable**.
3. Open [Google Auth Platform](https://console.cloud.google.com/auth/overview) in the same project. Under **Branding**, enter an app name, user support email and developer contact email. Under **Audience**, choose **External**. If the status is **Testing**, add the **dedicated** Gmail address under **Test users**.
4. Under **Data Access**, add `https://www.googleapis.com/auth/gmail.modify`. Gmail’s read-only scope cannot change a message’s read state or apply the paid label. `gmail.modify` grants broader access, which is why the mailbox is kept separate. The webshop order integration is configured separately.
5. In [Clients](https://console.cloud.google.com/auth/clients), click **Create client**, select **Desktop app**, name it, and download the client JSON. Keep it outside the repository. There is no Home Assistant callback URL to register.

**Testing vs. long-term use:** Google generally expires refresh tokens for External apps in **Testing** after seven days when Gmail access is requested. For long-term use, use **Audience → Publish app** (In production) and authorize again. Google may still show an unverified-app notice or impose its restricted-scope policies. Check that the consent screen shows your own project and the dedicated account; if Google blocks it, review the project’s audience and verification requirements. See Google’s [refresh token expiration rules](https://developers.google.com/identity/protocols/oauth2#expiration) and [verification exemptions](https://support.google.com/cloud/answer/13464323).

## 2. Authorize the dedicated account

Run the repository helper on the **computer where your browser runs**, with Python 3 installed. If Home Assistant OS runs in a VM, leave it running there; run the helper on your desktop or laptop. Google redirects the browser to `127.0.0.1` on that computer. The HAOS VM only needs outbound HTTPS access to Google. From the repository root, for example in Windows PowerShell:

```powershell
py -3 .\scripts\authorize_invoice_gmail.py "$HOME\Downloads\client_secret_your_file.json" bills.example@gmail.com
```

On macOS or Linux:

```sh
python3 scripts/authorize_invoice_gmail.py "$HOME/Downloads/client_secret_your_file.json" bills.example@gmail.com
```

1. Replace both examples with your downloaded filename and your dedicated address. In the Google account chooser select the **dedicated** account and allow the requested Gmail access. The helper uses a temporary loopback callback on your computer. When the browser returns, find the `huishoudboek-gmail-….json` path printed in the terminal.
2. In the Home Assistant Huishoudboek app, open **Instellingen → Facturen** and find **Facturen per e-mail**. Enter the exact dedicated Gmail address and select the `huishoudboek-gmail-….json` file under **Autorisatiebestand kiezen**. Huishoudboek verifies the account against Gmail. After it shows the mailbox as connected, delete the temporary authorization file from your computer. Treat it as a password while it exists.
3. The scan starts disabled. In **Vertrouwde doorstuuraccounts**, enter the addresses you will forward **from**, one per line. In the separate **Bekende factuurafzenders** section, use **Afzender toevoegen** to enter an original supplier address. For 4411, use **Betaalportaal toevoegen** in the sender form to save and select **4411 → `https://mijn.4411.be`**, then click **Afzender opslaan**. The portal’s **Afschriften** page lists open statements.
4. Choose `Betaald` or `Paid` and a scan interval. Check **Facturen automatisch scannen**, save, then use **Nu scannen** to test. No label needs to be created manually. The app creates the chosen label when first needed.

The localhost preview shows these settings with the controls disabled. Use the Huishoudboek app inside Home Assistant for the upload, Gmail scanning and push reminders.

## 3. Forward and check a bill

1. In your main Gmail account, open a bill and click **Forward / Doorsturen**. Address it directly to the dedicated mailbox in **To**. Keep the original forwarded header, body and PDF attachments. Use a harmless test invoice first.
2. In Huishoudboek, check **Te betalen facturen**. Automatic registration requires a configured outer forwarding address, a verifiable aligned DKIM signature over the forwarded message and recipient, and clear payment details. An embedded `From:` or a display name does not authorize an automatic import. Gmail filters or other automatic forwarding can preserve the original sender or recipient; if you use such a route, test it first and expect ambiguous messages under **Te verifiëren**.
3. A saved bill is marked read in the dedicated mailbox. If it is under **Te verifiëren**, open the original, verify the details and register it. The message remains unchanged until registration. Already-read messages are also eligible for import.
4. Pay outside Huishoudboek, then choose **Betaling uitgevoerd**. The chosen label is applied on the next successful sync, once every bill from that Gmail message is marked paid. If a Google request fails, check **Instellingen → Facturen → Facturen per e-mail** for pending updates and use **Nu scannen** to retry.

If the token expires or you revoke it, repeat section 2 with the same account. Existing bills and message links are kept. To stop the integration, click **Gmail ontkoppelen** in Huishoudboek and remove its access in the dedicated account’s [Google connections settings](https://myaccount.google.com/connections). Huishoudboek database exports do not contain OAuth credentials; full Home Assistant backups of the app data can include them, so keep those backups private.

## Optional: enable Companion App reminders

In Home Assistant, create an automation and use **Edit in YAML**. Select your phone’s `notify.mobile_app_…` action in place of `notify.mobile_app_je_telefoon`:

```yaml
alias: Huishoudboek factuurherinnering
triggers:
  - trigger: event
    event_type: huishoudboek_invoice_reminder
actions:
  - action: notify.mobile_app_je_telefoon
    data:
      message: "{{ trigger.event.data.message }}"
      data:
        url: "{{ trigger.event.data.url }}"
        clickAction: "{{ trigger.event.data.url }}"
        tag: "{{ trigger.event.data.tag }}"
mode: queued
```

Open **Instellingen → Facturen → Factuurherinneringen** in Huishoudboek and click **Testmelding versturen**. Tap the push on the selected phone: it should open **Te betalen facturen** inside Home Assistant. For a real reminder it opens the bill itself. If your Home Assistant version uses a different app panel route, put the local path of the Huishoudboek panel (without the hostname, a trailing `/facturen`, or an `/api/hassio_ingress` token) in **Home Assistant-app-pad** and test again. Direct invoice links depend on the Home Assistant frontend forwarding the route to the app iframe; update Home Assistant if it only opens the panel. Enable and save reminders after the test. The default is three days before the confirmed deadline; a due-date reminder is optional.
