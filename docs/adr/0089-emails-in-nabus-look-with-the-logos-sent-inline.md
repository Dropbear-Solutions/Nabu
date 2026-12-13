# 89. Emails in Nabu's look, with the logos sent inline

- Status: Accepted
- Date: 2026-12-13
- Requirement: ADM-10 (email through Microsoft Graph or SMTP), COL-06 (notification emails), L10N-06 (emails in the
  recipient's language)
- Builds on: ADR 0029 (localisation), ADR 0041 (notification emails)

## Context

Every email Nabu sends (invitations, email confirmation, password resets, the test email, the Microsoft credential
warnings, and notifications, one at a time or as the daily digest) was a heading, some paragraphs and a Bootstrap-blue
button on a grey page, with no logo. Two classes, `EmailTemplates` and `NotificationEmails`, each wrote that page.
Emails should look like they come from Nabu, show who makes it (Dropbear Solutions), and look the same in Outlook,
Gmail and Apple Mail.

A logo in an email can be:

- **linked** from the Nabu server (`https://nabu.example.com/...png`): the recipient's mail app must reach the server,
  and Outlook and many others show no linked image until the reader asks;
- **a `data:` address** in the HTML: Gmail and Outlook show none;
- **inline**: sent with the email as a part of its own (`multipart/related`), which the HTML shows by its Content-ID
  (`cid:`). Every common mail app shows these without asking.

## Decision

- **One look, in `EmailLayout`,** that both classes use: a white card, 600 pixels wide at most, with Nabu's indigo
  (`#3730A3`, the colour of the extension's icon) along its top and the Nabu logo at its head; the heading and the
  message; an indigo button with its address written out under it; under the card, why the person gets the email
  (notifications) and the Dropbear Solutions logo with "Nabu is made by Dropbear Solutions." It uses tables and inline
  styles only, with a fixed-width table for Outlook, and asks mail apps for the light scheme. A hidden first line is
  the inbox preview (the message's first sentence). The plain-text email ends with the same credit.
- **The logos are sent inline.** They are PNGs embedded in Nabu.Infrastructure (`Email/Images`, twice the size they
  are shown at) and listed in `EmailImages`. The queued email still carries only the HTML and text; when the job sends
  it, the SMTP sender adds the logos the HTML shows as inline linked resources (MailKit), and the Graph sender as inline
  file attachments with their Content-ID. HTML that shows no logo is sent as before.
- **Every word is still localised.** The credit is one text, `Nabu is made by {0}.`, with the company's name as its
  value; the logos' alternative texts are the two names, which are not translated.

## Consequences

- Each email is about 20 KB larger (both logos); Graph's limit for a `sendMail` request is 4 MB.
- With images turned off, the names show in place of the logos, in bold indigo.
- Some mail apps list inline images as attachments as well as showing them.
- Changing the logos means replacing the PNGs in `src/Nabu.Infrastructure/Email/Images` with ones of the same shape,
  or changing their sizes in `EmailImages`. The large logos are in `docs/images/logo`.

## Alternatives considered

- **Linked images from the Nabu server.** No larger emails, but they depend on the server being reachable from the
  reader's mail app, and most mail apps hide them until the reader asks.
- **Logos added when the email is queued, in the job's payload.** The payload (`SendEmailJob`) is encrypted in the
  queue and erased once sent, so the logos would only make each job larger; they are the same in every email, and are
  added when it is sent instead.
