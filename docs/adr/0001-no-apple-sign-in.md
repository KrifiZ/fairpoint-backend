# ADR 0001: No Sign in with Apple at launch

- **Status:** Accepted
- **Date:** 2026-12-17
- **Issue:** #18

## Context

The system design asked for two social logins next to email and password: Google and Apple. Both are optional, since every user can still register with an email. Google sign-in is built and costs nothing to run.

Adding Apple would bring these costs and risks:

- **Fee.** It needs a paid Apple Developer Program membership, 99 USD a year, before a single user can sign in.
- **Cannot be tested locally.** Apple only accepts HTTPS return URLs on a real domain. It rejects `localhost` and plain `http`, and its `form_post` callback needs `SameSite=None; Secure` cookies. Each change can only be tried on the VPS or through a tunnel whose URL then has to be registered with Apple.
- **Email delivery.** Users can hide their email behind an `@privaterelay.appleid.com` address. Our verification, reset and notification emails reach them only once our sending domain is registered with Apple and passes SPF and DKIM. If that setup breaks, those users silently stop getting mail.
- **One more secret.** A `.p8` private key has to be mounted on the server, kept out of the repo and replaced if it leaks.
- **Thin user data.** Apple sends the user's name only on the very first sign-in, so a failed first attempt loses it.

There is also no obligation to offer it. App Store guideline 4.8 requires Sign in with Apple only in iOS apps that offer another third-party login. FairPoint is a web app only.

iPhone users lose nothing essential: they can use Google or email and password in Safari.

## Decision

FairPoint launches with email and password plus Google. Sign in with Apple is not offered. The Apple handler, its NuGet package (`AspNet.Security.OAuth.Apple`), its settings, its mounted key and the "Continue with Apple" button are removed.

`GET /api/auth/external/{provider}` stays generic, so another provider can be added without changing the route or the callback.

## Consequences

- No yearly fee, no `.p8` key to manage and no relay email setup.
- Every social login path can be tested locally on `http://localhost:5173`.
- The external callback trusts one signal only: Google's `email_verified` claim.
- Some users who prefer Apple, mostly for hidden emails, will pick email and password or leave at sign-up. We accept that until data says otherwise.

## Revisit when

- We ship a native iOS app with Google sign-in. Guideline 4.8 then makes Apple sign-in mandatory.
- Sign-up analytics or user feedback show people dropping off for lack of Apple sign-in.

Adding it back means restoring the handler in `Program.cs`, the button in the frontend's `SocialButtons`, the Apple settings in `docker-compose.yml` and `.env.example`, and the relay email setup described above.
