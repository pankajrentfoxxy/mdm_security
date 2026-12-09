# Devisafe Everywhere: voice and copy rules

Devisafe Everywhere appears in front of two very different people. One is a **vendor**, who needs confidence and precision. The other is an **end customer**, who may be stressed, behind on a payment, or locked out. Every message is written for the second person first.

## Principles
1. **Factual, calm and specific.** Say what happened, why (as a category), and what the person can do next.
2. **Never threaten, shame or blame.** Forbidden words on customer surfaces: *defaulter, illegal, police* (unless a vendor attaches a police complaint reference to a theft case), *seized, blocked forever, final warning, legal action*, and any all-caps text.
3. **Always offer a way out.** A support phone and email, how to pay (the vendor's link), and how to dispute.
4. **Honest about limits.** We never write "cannot be bypassed", "fully secure", "tamper-proof" or "guaranteed recovery". We name the layer, for example: "BitLocker keeps the disk unreadable if it is removed".
5. **Name the owner.** "This laptop is owned by {vendor} and managed with Devisafe Everywhere." The customer must always know who to contact, and it is never Devisafe Everywhere itself for payment matters.
6. **Plain English** (Hindi planned). Short sentences, no jargon on customer surfaces, and Indian date/time (IST, `9 Dec 2026, 4:30 pm`).

## Reason categories as the customer sees them
| Code | Customer-facing text |
|---|---|
| `non_payment` | Payment pending on your rental or instalment agreement |
| `non_return` | The rental period has ended and the laptop is due for return |
| `lost` | This laptop has been reported lost |
| `stolen` | This laptop has been reported stolen |
| `contract_breach` | Your agreement with {vendor} needs attention |
| `checkin_overdue` | This laptop has not connected to the internet for {n} days |
| `other` | {vendor} needs you to contact them about this laptop |

## Templates

**Restricted sign-in tile (credential provider):**
> **This laptop is restricted by {vendor}**
> Reason: {reason category text}
> Device reference: {asset_id}
> To restore access, contact {vendor}: {phone} · {email}
> Pay or check your account: {payment_link_or_QR}
> Think this is a mistake? Scan the code to raise a dispute.
> [ Enter unlock code ]

**5-minute warning before a Vendor Lock:**
> Save your work. This laptop will be restricted by {vendor} in {mm:ss}.
> Reason: {reason category text}. Contact {vendor}: {phone}.

**Check-in deadline warning (72 h / 24 h):**
> Please connect this laptop to the internet within {hours} hours. It has not checked in with {vendor} since {date}. If it does not connect, sign-in will be paused until it does.

**First sign-in disclosure:**
> This laptop is owned by {vendor} and managed with Devisafe Everywhere.
>
> **What is collected:** device details, hardware and security status, check-in times{, approximate location}{, Windows user name}{, installed apps}.
>
> **Never collected:** your files, screen, keystrokes, messages, browser history, camera or microphone.
>
> **What {vendor} can do:** send you notices; restrict sign-in under your agreement{; erase the laptop if it is reported stolen}.
>
> **Questions:** {phone} · {email} · Full policy: {link}
>
> [ I understand ]

**Precise location banner (Lost mode only):**
> Location is being shared with {vendor} because this laptop was reported lost.

## Vendor console copy
- Write state, not hope: "Queued — device offline since 4:10 pm", never "Locking…".
- Show impact before confirming: "The customer will not be able to use this laptop until you send an unlock code."
- When a plan blocks an action, say how to get it: "Available on Protect" or "Add a second approver to turn this on".
