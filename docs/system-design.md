# FairPoint System Design

Oct 7, 2026 · @Michael

## Overview

FairPoint is a web app where a couple records, uploads or pastes an argument and gets back a clean script and a verdict on who argued more fairly, with a score per person. They can post it anonymously to the public court, where logged-in users vote before they see the crowd split and the AI's verdict. Everything runs on one VPS with a React frontend, a C# backend and self-hosted speech-to-text. This revision matches the frontend design ([FairPoint Design Draft 2](https://claude.ai/artifact/Eqr4gns8iFZG8LPxtZ2m19)).

| Decision | Choice |
| --- | --- |
| Platform | Web app only |
| Stack | React + ASP.NET Core (C#) |
| Hosting | One VPS (Hetzner class, 4 vCPU / 8 GB), Docker Compose, nginx in front; move to Azure as traffic grows |
| Speech-to-text | Self-hosted faster-whisper on the VPS; paid API only as fallback |
| Input | Record in the browser, upload audio/video (MP3, M4A, WAV, MP4, MOV), or paste a chat or upload a WhatsApp/Messenger export (.txt or .zip) |
| Live recording | 30-second chunks transcribed in the background, nothing shown live, progress only |
| Languages | Auto-detect, or the user picks one (English, Polski, Deutsch, Español) |
| Participants | Exactly two people |
| Target users | Couples |
| Verdict | Fair arguing on four criteria (on topic, listening, consistency, respect), each scored 0 to 10; not fact-checking |
| Accounts | Only the recorder needs one. Email and password, or Google. A 6-digit code verifies the email |
| Consent | "We both agree" box on every argument; a second "my partner agreed" box before posting to the court |
| Public court | Case name, topic and a 3, 7 or 14-day voting window. Names become Partner A / Partner B |
| Voting | Logged-in users only, one vote per account, final once cast. The crowd split and AI verdict unlock after voting |
| Notifications | In-app bell and notifications page, plus email through Azure Communication Services, with per-type email switches |
| Retention | Audio, video and raw chat text deleted right after processing; script and verdict kept until the user deletes them |
| Plans | Free: 3 arguments a month. Pro: €10 a month, 100 arguments, longer uploads, script download, unlimited court cases, history and trends |
| Payments | Stripe (assumed; the design doesn't name a provider) |

## Architecture

Seven containers and one media volume run on one VPS under Docker Compose. Those are nginx, the API, PostgreSQL, the job worker and speech-to-text, plus Prometheus and Grafana for metrics (not drawn). Only transcripts go to the Claude API, only notification text goes to the email service, and audio goes to the paid speech API only when the fallback triggers.

&#91;embedded content: FairPoint architecture · one VPS, two outside services\]

The job worker can start inside the API process (Hangfire server) and move to its own container when load grows. It pushes progress to the browser through the API's SignalR hubs. Two outside services are not drawn. The API calls Stripe for Checkout and the customer portal, and receives its webhooks. It also talks to Google for sign-in.

## Processing pipeline

Uploads and live recordings take the same path after the audio is on the server, so there is one pipeline to build and test. Every step is a background job in a queue, and the browser only watches progress.

**Options set on the New argument screen.** These are stored on the argument: an optional title, the language (auto-detect or a chosen one), the "We both agree" consent (required), "Email me when the verdict is ready", and "Post to the public court after the verdict". The last option opens the court posting form once the verdict is in. It never posts automatically.

**Upload path**

1. The browser uploads the file in parts (resumable, so a dropped connection does not restart it). Suggested limit: 60 minutes or 500 MB, adjustable.
2. The API checks the free-plan quota and the consent checkbox, saves the file to local disk, creates an argument with status `Queued`, and enqueues a job.
3. **Extract audio:** ffmpeg converts it to 16 kHz mono WAV, and the original video is deleted at once.
4. **Transcribe:** the speech-to-text service runs faster-whisper with language auto-detect and returns words with timestamps.
5. **Label speakers:** diarization over the whole audio, fixed to exactly 2 speakers, assigns each word to Speaker 1 or Speaker 2. The recorder then names them, and the public view swaps the names for Partner A / Partner B.
6. **Analyse:** the AI step writes the script, the summary and the verdict (see the next section).
7. **Clean up:** the WAV is deleted, results are saved, status becomes `Done`, and the browser is notified.

**Live recording path**

1. The browser records the microphone with MediaRecorder and sends a chunk every 30 seconds.
2. Each chunk is queued and transcribed as it arrives. The page shows only progress ("processing, 4 parts done").
3. On stop, the last chunk is sent and the chunks are joined into one audio file.
4. Speaker labelling runs once over the joined audio, because per-chunk labels would swap speakers between chunks. Chunk transcripts are then matched to speakers by timestamp.
5. From here it continues at step 6 of the upload path.

**Text path**

1. The user pastes the conversation or uploads a chat export as .txt, .md (Windows) or .zip from WhatsApp, or .json or .zip from Messenger, which has no .txt export (only the chat text in the .zip is read; attached media is never unpacked). Limit: 50,000 characters.
2. A parser reads the sender name and timestamp of each message. Pasted text without names asks the user to mark who wrote which lines.
3. Exactly two senders are required. A group chat is rejected with a clear message.
4. The user confirms which sender is which, and the job skips straight to step 6 (Analyse) of the upload path. There is no audio, speech-to-text or speaker labelling, so text arguments are faster and cheaper.
5. The original text is never stored: it is read in one request and forgotten. Only the message list (as the transcript), the script and the verdict are kept.

**Queue and fallback**

- The queue is Hangfire on PostgreSQL. It needs no extra service, and its dashboard shows stuck jobs.
- The speech-to-text service handles 1 job at a time, so a busy server means waiting, not crashing.
- If a job waits longer than a set limit (for example 10 minutes) or speech-to-text fails twice, the job goes to the paid speech API instead.
- Processing time on a 4 vCPU CPU is not measured yet. Benchmarking faster-whisper model sizes on a real 15-minute recording is the first build task.

**What the processing screen shows.** The screen lists six steps: audio received (with its length), transcribed (number of 30-second pieces and language), who said what, writing the script, scoring, and verdict. It also shows a percentage, "step 4 of 6" and a time estimate. While the script is written, its lines stream to the browser one by one ("writing line 6, about 14 lines"). The verdict stays hidden until scoring finishes. The user can close the tab and gets a notification and email when it's done. The time estimate comes from the measured average per step, kept in metrics.

## Verdict, script and summary

The AI step makes two calls to Claude Sonnet 5.5, each returning structured JSON. The first writes the script and summary, and the second judges the verdict from the full speaker-labelled transcript, not from the script, so a condensed retelling can't tilt it. The transcript is sent and paid for twice. Prompt caching doesn't help: the response schema is part of the cached prefix, so two calls with different schemas share nothing. All output is in the conversation's own language.

**Script.** Two columns: the speaker, then a condensed third-person retelling of each turn ("Asks what is needed to start…"). Short direct quotes appear only for key lines. Filler, repeats and crosstalk are dropped, and consecutive turns on one point are merged.

**Summary.** The topic of the argument, each person's position in 1 to 2 sentences, and where they ended up (agreed, compromise or unresolved).

**Verdict: fair arguing.** Each person gets a score from 0 to 10 on four criteria, each with a one-line reason. The four criteria have equal weight. The verdict also names the 1 to 5 moments that decided it: a quote with its speaker and time, a tag from a fixed list, and a one-line reason. The frontend shows each tag as a label with its effect:

| Tag | Label | Criterion |
| --- | --- | --- |
| old\_fight | OLD FIGHT DRAGGED IN −1 | On topic |
| changing\_subject | CHANGING THE SUBJECT −1 | On topic |
| back\_on\_topic | BACK ON TOPIC +1 | On topic |
| names\_real\_issue | NAMES THE REAL ISSUE +1 | On topic |
| not\_listening | NOT LISTENING −1 | Listening |
| putting\_words\_in\_mouth | PUTTING WORDS IN THEIR MOUTH −1 | Listening |
| acknowledges\_other\_side | HEARD THE OTHER SIDE +1 | Listening |
| asks\_to\_understand | ASKS TO UNDERSTAND +1 | Listening |
| moving\_goalposts | MOVING THE GOALPOSTS −1 | Consistency |
| contradiction | CONTRADICTION DETECTED −1 | Consistency |
| compromise\_offered | COMPROMISE OFFERED +1 | Consistency |
| concedes\_fair\_point | CONCEDES A FAIR POINT +1 | Consistency |
| always\_never | ALWAYS / NEVER −1 | Respect |
| insult | INSULT −2 | Respect |
| contempt | CONTEMPT −2 | Respect |
| walking\_out | WALKING OUT −2 | Respect |
| apology | APOLOGY +1 | Respect |
| calm\_feelings | SAYS HOW THEY FEEL +1 | Respect |
| de\_escalates | DE-ESCALATES +1 | Respect |

The label is for display: the scores are given per criterion, not added up from the moments. The list has nearly as many good tags as bad ones (9 and 10), because a list of faults alone makes Claude hunt for faults and leaves no way to credit the person who repairs the argument.

| Criterion | What it measures | Weight |
| --- | --- | --- |
| On topic | Sticks to this issue instead of dragging in old fights | 25% |
| Listening | Responds to what was actually said, not to what they expected to hear | 25% |
| Consistency | Doesn't contradict their own points or move the goalposts | 25% |
| Respect | No insults, contempt or walking out mid-sentence | 25% |

**Win rate.** It is shown as each person's share of the combined score, for example "Leo 81%, Maya 19%", with real names in the private view and Partner A / Partner B in the court. A gap under 5 points is shown as a draw. The summary is two or three sentences on what both wanted and how it went.

**Verdict page actions.** Rename people (the stored speaker names), take it to the court, download the script (Pro: a text file from the API, or a PDF saved from the browser's print of the script page, so the server needs no PDF library), and delete the argument. The page also shows when the source file was deleted, which comes from `media_deleted_at`.

**Safety.** The verdict call also checks for threats, abuse, coercion or self-harm. If any are found, or Claude declines to judge the conversation, no winner or score is shown. The user sees a short, neutral message with support resources for their country, and the argument cannot be made public.

## Data model

The data lives in PostgreSQL with EF Core. Login, password reset and Google sign-in use ASP.NET Core Identity's own tables, which are not listed below. Transcript, script and verdict are stored as JSONB, because they are always read whole and their shape will change while the prompts are tuned. No audio, video or raw chat text is ever stored in the database.

| Table | Key fields | Notes |
| --- | --- | --- |
| users | id, display\_name, email, email\_verified\_at, password\_hash (null for Google-only), age\_confirmed\_at, terms\_accepted\_at, terms\_version, product\_updates\_opt\_in, plan, closing\_at | Extends Identity's user. closing\_at is set when the account is closed; a job deletes everything within 30 days |
| user\_logins | user\_id, provider (google), provider\_key | Identity's external login table |
| one\_time\_codes | user\_id, purpose (verify\_email, login\_link), code\_hash, expires\_at, used\_at, attempts | 6-digit email code lasts 15 minutes, max 5 attempts. Login link lasts 15 minutes. Password reset uses Identity's token, valid 30 minutes |
| arguments | id, owner\_id, source (record, upload or text), title, language (auto or a code), status, duration\_sec, message\_count, speaker\_a\_name, speaker\_b\_name, consent\_at, email\_when\_done, post\_after\_verdict, media\_deleted\_at, error, created\_at, done\_at | Status: Uploading, Queued, Transcribing, Labelling, Writing, Scoring, Done, Failed, Flagged |
| recording\_chunks | argument\_id, seq, received\_at, status, text\_json | Live recordings only; audio deleted after the final pass |
| transcripts | argument\_id, segments (JSONB: start, end, speaker, text) | Word-level timing kept for quotes |
| results | argument\_id, script, summary, verdict (JSONB: per-criterion scores and reasons, moments with tags, win rate), safety\_flag, model, tokens\_in, tokens\_out, cost\_usd | Cost per argument tracked from day one |
| court\_cases | id, case\_no (sequence, shown as #0412), argument\_id, owner\_id, name, topic, duration\_days (3, 7 or 14), partner\_consent\_at, opened\_at, closes\_at, status (open, closed, removed, hidden), votes\_a, votes\_b, final\_a\_pct, share\_token, daily\_summary | Anonymised copy of script and summary stored with the case |
| votes | case\_id, user\_id, choice (A or B), reasons (set of criteria), created\_at | Primary key (case\_id, user\_id): one vote per account, no updates allowed |
| reports | case\_id, user\_id, reason, created\_at | Three reports hide a case until reviewed |
| notifications | id, user\_id, type, title, body, link, created\_at, read\_at | Types: verdict\_ready, court\_votes, case\_closed, pro\_active, email\_verified, quota |
| notification\_settings | user\_id, verdict\_ready, court\_votes, daily\_summary, product\_news | Email switches; account and payment emails ignore them |
| subscriptions | user\_id, stripe\_customer\_id, stripe\_subscription\_id, status, current\_period\_end, cancel\_at\_period\_end | Updated only from Stripe webhooks |

## API endpoints and progress updates

The API is REST under `/api`, plus two SignalR hubs so the browser never polls. Reading the court docket and a case's script needs no login. Everything else does.

| Method | Path | Purpose |
| --- | --- | --- |
| POST | /api/auth/register | Name, email, password, 18+ and terms ticks, product-updates opt-in; sends the 6-digit code |
| POST | /api/auth/verify-email | Check the 6-digit code; GET /api/auth/verify-email?token= handles the email's button |
| POST | /api/auth/verify-email/resend | Resend the code (once every 45 seconds) |
| PUT | /api/auth/email | "Wrong email? Change it" before verification |
| POST | /api/auth/login, /api/auth/logout | Cookie session; "Keep me logged in" makes the cookie persistent |
| GET | /api/auth/external/google | Start Google sign-in; the callback creates or links the account |
| POST | /api/auth/login-link | Court login: email a one-time login link that also creates the account |
| POST | /api/auth/forgot-password | Always answers the same way, whether or not the email exists; sends a 30-minute reset link |
| POST | /api/auth/reset-password | New password, with an option to log out all other devices |
| GET, DELETE | /api/me | Profile; DELETE closes the account |
| GET | /api/me/usage | Arguments used this month and the plan limit |
| POST | /api/arguments/parse-chat | Read a chat export or pasted text and return its messages to check. Saves nothing |
| POST | /api/arguments | Create an argument: source, consent, title, language, email\_when\_done, post\_after\_verdict, and the checked messages for text arguments. Checks the quota |
| PUT | /api/arguments/{id}/upload | Upload a file in parts (resumable) |
| POST | /api/arguments/{id}/chunks/{seq} | Send one 30-second live chunk |
| POST | /api/arguments/{id}/stop | End a live recording and start the final pass |
| GET | /api/arguments | My arguments, newest first |
| GET | /api/arguments/{id} | Status, script, summary and verdict |
| PUT | /api/arguments/{id}/speakers | Rename people |
| GET | /api/arguments/{id}/script.pdf, script.txt | Script download (Pro) |
| DELETE | /api/arguments/{id} | Delete the argument and everything derived from it, including its court case. An empty row with only dates stays, so deleting doesn't give back the monthly quota |
| POST | /api/court/cases | Post a verdict to the court: argument, name, topic, days, partner consent |
| GET | /api/court/cases | Docket. sort = trending, newest, close or unvoted; topic; cursor paging ("Load more") |
| GET | /api/court/cases/{no} | One case: anonymised script and summary, vote count. No split unless the caller has voted |
| POST | /api/court/cases/{no}/vote | Vote A or B, with optional reasons. Returns the split |
| GET | /api/court/cases/{no}/result | Crowd vs AI, reasons, key moment, next case. 403 until the caller votes or the case closes |
| POST | /api/court/cases/{no}/report | Report a case |
| GET | /api/court/me/stats | Your votes, agreed with the crowd, agreed with the AI |
| GET, PATCH, DELETE | /api/court/cases/{no}/owner | Owner page: live stats, hourly split, reasons; settings; remove from court |
| GET | /api/court/shared/{token} | Read-only owner view for the partner, who has no account |
| GET | /api/notifications | Filter: all, unread, verdicts, court or account; cursor paging |
| POST | /api/notifications/read-all, /api/notifications/{id}/read | Mark read |
| GET, PUT | /api/me/notification-settings | Email switches |
| POST | /api/billing/checkout | Start a Stripe Checkout for Pro |
| POST | /api/billing/portal | Stripe customer portal: manage, cancel, receipts |
| POST | /api/webhooks/stripe | Payment and subscription events; the only thing that changes a plan |

**SignalR hubs.**

- `/hubs/progress`: the browser joins its argument's group and receives `StepChanged` (step, of 6, percent, time estimate), `ChunkProcessed` (pieces done, for the recording screen), `ScriptLine` (each script line as it is written), `Done` and `Failed` with a readable reason.
- `/hubs/live`: one connection per logged-in tab. It carries `NotificationCreated` with the new unread count for the bell, and `VotesUpdated` for the owner page of an open court case.

## Accounts and sign-in

Only the person who records needs an account, and the partner never does. Sign-in uses ASP.NET Core Identity with a secure, HTTP-only cookie.

- **Register:** name, email and password. A strength bar is shown and the minimum is 10 characters. Two required ticks, "I'm 18 or older" and "I agree to the Terms and Privacy Policy", are stored with a timestamp and the terms version. Product updates are an optional opt-in.
- **Verify email:** a 6-digit code is emailed. It lasts 15 minutes and allows 5 attempts, with a resend button every 45 seconds. The email also has a "Verify my email" button that signs a one-time token. The user can fix a wrong email before verifying. Resetting the password through the emailed link also verifies the email. Accounts still unverified after 7 days are deleted by a daily job, so nobody can hold an address they don't own. An unverified account can sign in but cannot start an argument or vote.
- **Log in:** email and password, with "Keep me logged in", which makes the cookie persistent. Five failed tries lock the account for 15 minutes.
- **Google:** OpenID Connect sign-in (no Apple, see [ADR 0001](adr/0001-no-apple-sign-in.md)). The first sign-in creates the account with the email already verified. These accounts have no password, so forgot-password points them back to the same button.
- **Login link:** the court's "Log in to vote" sends a one-time link that lasts 15 minutes. The same link creates an account for a new email, and voting doesn't use the monthly argument quota.
- **Forgot and reset password:** the reply is always "If this email has an account, a link is on its way". The reset link lasts 30 minutes. Saving a new password can log out all other devices by rotating Identity's security stamp, and a confirmation email is always sent.
- **Close account:** the account is hidden at once. A daily job deletes its arguments, scripts, verdicts and court cases within 30 days, as the Terms say.

## Public court

A case is an anonymised copy of a finished verdict. Strangers vote on it before they see the crowd split or the AI verdict.

**Posting a case**

1. From the verdict page, "Take it to the court" opens the form: case name (3 to 60 characters), topic (Food, Chores, Money, Family, Plans, Home or Other), and voting time (3, 7 or 14 days).
2. The "my partner agreed to this going public" box is required and stored as `partner_consent_at`.
3. One AI call makes the court copy: it rewrites the script, summary and the AI's key moments with Partner A and Partner B for the two names (inflected forms included), and a general phrase for other people, places, workplaces and handles. A plain match then replaces any exact real name left over. The same call checks the case name: if it holds an identifying detail, posting is refused with the details listed and the user edits the name. Score reasons are not copied, only the numbers. Measured on a Polish argument: no names or places left, about $0.01 per posting.
4. The case gets the next case number (#0412) and opens. A Hangfire job is scheduled for `closes_at`. Flagged arguments (abuse signals) can never be posted.

**Docket and voting**

- The docket can be sorted by Trending (votes in the last 24 hours, weighted by age), Newest, Close calls (split between 45% and 55% after at least 100 votes) and Not voted yet, and filtered by topic, with cursor paging.
- Each row shows the case number, name, topic, source ("Chat, 7 messages" or "Recording, 14 min"), age and vote count. The split appears only if the viewer has voted. The API enforces this, so it is never just hidden in the UI.
- A vote is A or B, plus optional reasons from the four criteria. It is one per account and final, enforced by the primary key with no update endpoint. Owners can't vote on their own case. Voting returns the split and unlocks the result page.
- The result page shows the crowd split, the AI verdict, whether they agree, the reasons voters picked, the AI's key moment, your agreement record ("10 of 13") and the next case.
- Report hides a case after three reports until it is reviewed. Cases that harass, identify or mock people are removed, as in the Terms.

**Owner page.** Only the poster sees it, plus the partner through a private read-only share link. It shows total votes and the last hour's change, the crowd vs the AI, the time until close, the Partner A share hour by hour (computed from vote timestamps and cached for 5 minutes) and why people voted. Settings cover the daily summary email, sharing with the partner, copy link and remove from court. Live numbers arrive through `VotesUpdated`.

**Closing.** At `closes_at` the job freezes `final_a_pct` and sets the status to closed, and the result becomes public to everyone. It then notifies the owner and every voter ("A case you voted on closed").

## Plans and Pro

The quota is checked when an argument is created, before any processing cost, and court votes never count against it.

|  | Free | Pro |
| --- | --- | --- |
| Price | €0 | €10 a month |
| Arguments a month | 3 | 100 |
| Upload length | 60 minutes for now, \[FREE MAX\] still to decide | 60 minutes for now, \[PRO MAX\] still to decide |
| Script download | No | Text file, and PDF through the browser's print |
| Court cases at once | 2 for now (`Court:FreeOpenCases`), \[FREE CASES\] still to decide | Unlimited |
| Argument history and trends | No | Yes |

- **Payments:** Stripe Checkout starts Pro, and the Stripe customer portal handles changing card, cancelling and receipts. Stripe also emails the receipt. Stripe is my assumption, since the design doesn't name a provider, and it works the same if FairPoint later moves to Azure.
- **Webhooks:** `checkout.session.completed`, `customer.subscription.updated` and `deleted`, and `invoice.payment_failed` are the only things that change `plan`. Each event is processed once (event id stored).
- **Pro activated:** sends the "You're Pro" notification and email with the renewal date. The verdict, court and processing pages read the plan from `/api/me`.
- **Cancelling:** stops the next payment, and Pro stays until `current_period_end`, as the Terms say.

**When Pro lapses.** Existing arguments, scripts and open court cases stay. Only new arguments, uploads and cases follow the free limits again.

## Notifications, CI/CD and metrics

Notifications reach users in-app and by email. CI/CD runs on GitHub Actions, and metrics run as two extra containers on the same VPS.

**In-app notifications.** Every event writes one row to `notifications` and pushes `NotificationCreated` with the new unread count over `/hubs/live`. The navbar bell shows the count and a dropdown of the latest four, with "Mark all read" and "See all". The notifications page groups them into Today and Earlier, shows unread dots, filters by All, Unread, Verdicts, Court and Account, and links each one to its page. Rows older than 90 days are deleted.

**Email notifications.** The job worker sends email through Azure Communication Services Email, using its .NET SDK (Azure.Communication.Email). It costs $0.25 per 1,000 emails plus $0.12 per GB ([Azure email pricing](https://learn.microsoft.com/azure/communication-services/concepts/email-pricing)), so about 2,000 emails a month at 500 arguments costs about $0.50. Azure was chosen over Amazon SES ($0.10 per 1,000) because the plan is to move FairPoint to Azure as traffic grows, and one cloud account is simpler than two. Set up a custom sending domain with SPF, DKIM and DMARC before launch. Emails are queued as Hangfire jobs, so a failed send retries without blocking processing. Until there is a sending domain, the same sender can use any SMTP account instead (Email:Smtp settings, for example Gmail with an app password, free at this volume); SMTP is used whenever it is configured.

| Event | In-app | Email | Email switch |
| --- | --- | --- | --- |
| Verification code | No | 6-digit code and button | Always sent |
| Email verified | Yes | No | None |
| Login link (court) | No | One-time link | Always sent |
| Password reset link and password changed | No | Yes | Always sent |
| Verdict ready | Yes | If the argument's "Email me" box was ticked | Verdict is ready |
| Processing failed | Yes | Yes, with the reason and a retry link | Verdict is ready |
| Votes on my court case | Yes, at 100, 500 and 1,000 votes | Yes, at the same milestones | Votes on my court cases |
| Daily court summary | No | Once a day, only with new votes | Daily court summary (also on the owner page) |
| A case I voted on closed | Yes | No | None |
| Quota reached | Yes | Yes | Always sent |
| Pro active, payment failed, renewal | Yes | Yes (Stripe sends receipts) | Always sent |
| Product news | No | A few times a year | Product news (off by default) |

Emails come from `hello@fairpoint.app` and never contain transcript or script text, since inboxes are often shared or read on lock screens. Account and payment emails ignore the switches, as the notifications page says.

**CI/CD (GitHub Actions)**

1. On every pull request, build and test the .NET API, the React app and the Python speech-to-text service, then lint and check types.
2. On merge to main, build Docker images and push them to GitHub Container Registry, tagged with the commit hash.
3. Deploy over SSH to the VPS: `docker compose pull && docker compose up -d`, then run EF Core migrations as a one-off container before the API starts.
4. After deploy, a health check calls `/health`. If it fails, the previous image tag is redeployed.

Secrets (database password, Claude API key, email key) live in GitHub Actions secrets and an `.env` file on the server, never in the repo.

**Metrics and monitoring**

- **Prometheus** scrapes the API (OpenTelemetry metrics for .NET), the speech-to-text service, PostgreSQL and the host (node exporter).
- **Grafana** shows dashboards for queue length and wait time, processing time per step, speech-to-text speed against real time, AI cost per argument and per day, error rate, disk and CPU use, and sign-ups, arguments and votes per day.
- **Alerts** (Grafana to email): queue wait over 10 minutes, any job failure rate over 5% in an hour, disk over 80%, AI spend over a daily limit, and the site down (an external uptime check).
- **Logs:** structured logs from Serilog, kept 14 days. They must never include transcript text.

## Hosting, cost, security and build order

The estimated cost is about €36 a month for the server plus about $0.06 per argument for the AI step, so 500 arguments a month comes to roughly $65 to $70. Speech-to-text runs on the server, so it costs nothing extra except when the paid fallback is used.

| Item | Monthly cost | Source |
| --- | --- | --- |
| VPS, Hetzner CPX32 (4 vCPU, 8 GB) | €35.99 | [Hetzner 2026 prices](https://findstack.com/resources/hetzner-price-increase-2026) |
| AI step, Claude Sonnet 5.5 ($2 in / $10 out per million tokens) | about $0.06 per argument (estimate, not measured) | Anthropic API pricing |
| Paid speech-to-text fallback | about $0.18 per audio hour, only when used | [STT price comparison](https://soniox.com/compare/stt/pricing) |
| Backups (off-site storage of the database only) | a few euros | Not priced yet |

**Security and privacy**

- HTTPS only. For now the server is a Raspberry Pi 5 at home and FairPoint is private: `tailscale serve` ends HTTPS with a tailnet certificate and reaches nginx on 127.0.0.1, so only devices in the tailnet can open it and no port is open to the internet. The one public path is Stripe's webhook: Tailscale Funnel serves `/api/webhooks/stripe` alone on port 8443 (every other path there is a 404), and the API accepts only events signed with the endpoint's secret. On a VPS later, nginx gets Let's Encrypt certificates from certbot instead. Audio and video are kept on disk only while processing and deleted after, including on failure (a cleanup job removes anything older than 24 hours).
- The database is encrypted at rest on the volume and backed up nightly off-site. Users can delete an argument fully at any time.
- Rate limits apply on login, upload and voting. Each user can access only their own arguments.
- Transcripts are sent to the AI provider for analysis. The privacy policy must say so, and data processing terms should be checked before launch.

**Account and court security**

- Passwords are hashed with Identity's default (PBKDF2). Codes, login links and reset tokens are stored only as hashes and are single-use.
- Rate limits cover register, login, code checks (5 per code), resend (45 seconds), forgot-password (3 an hour per email) and votes. Forgot-password never reveals whether an email exists.
- Google sign-in links only to an email Google marks as verified.
- Court responses never include real names, the owner id or the split before the caller votes. The anonymised copy is made once at posting, so later renames don't leak.
- Stripe webhooks are checked with the signing secret and processed once per event id.

**Risks and open questions**

- CPU transcription speed is unmeasured, and it decides how many users one server can carry.
- Diarization quality on two similar voices, or on phone recordings, may need the user to fix speaker names.
- AI verdict fairness needs a test set of real (consented) arguments before launch.
- Decided in December 2026: Pro is €10 a month for 100 arguments; free stays at 3. Still open: upload length per plan (\[FREE MAX\], \[PRO MAX\]; 60 minutes for both until then) and free court cases at once (\[FREE CASES\]; 2 until then). Payment provider: Stripe. The vote-milestone and "close call" thresholds are also my defaults.

**Build order**

1. Benchmark faster-whisper and diarization on the target VPS with a 15-minute two-person recording.
2. Set up the repo, CI/CD and metrics, then build the upload pipeline end to end: API, queue, speech-to-text service, AI step, results page.
3. Add live recording with 30-second chunks and the progress indicator.
4. Add accounts (register, verify, login, Google, login link, forgot and reset password), quota and the notifications bell and page. Then build the public court: posting, docket, voting, results, owner page, closing and reporting.
5. Add Pro with Stripe Checkout, the portal and webhooks, then the safety review, Terms and Privacy review by a lawyer, and launch.
