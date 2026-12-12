# CampusCore — Full Test Report (12 Dec 2026)

Branch: `test/full-audit-responsive` (not pushed, not deployed).
Live site tested: https://campuscore-one.vercel.app (read-only: no data was created, changed or deleted).

## 1. Results at a glance

| Check | Before | After |
|---|---|---|
| Backend unit tests | 144 pass | 158 pass (14 new) |
| Backend integration tests | 10 pass | 10 pass |
| Frontend type check + build | pass | pass |
| Frontend lint | ~130 warnings | 53 warnings (none blocking) |
| Vulnerable NuGet packages | 4 (high) | 0 |
| Vulnerable npm packages | 3 (high) | 0 |
| Pages overflowing at 375 px (phone) | 3 tables cut off, 10 cramped grids | 0 of 18 signed-in pages |
| Pages overflowing at 768 px (tablet) | 2 | 0 |

## 2. White-box testing (code review + automated)

| # | Severity | Finding | Status |
|---|---|---|---|
| W1 | Critical | Every changed/reset password was also saved in readable form (`users.default_password`) and sent to the HOD's browser in the students/teachers lists. | **Fixed.** Users' own passwords are never kept readable; stale copies are wiped on server start (`DatabaseSeeder.ClearSelfChosenPasswordsAsync`). HOD sees only a temporary password, and only until the user replaces it. |
| W2 | Critical | Login accepted the readable copy as a fallback to the hash. | **Fixed.** Removed. |
| W3 | Critical | Student/teacher default passwords follow a guessable pattern (`rah@123`, `kom$123`). | **Kept by owner's decision.** Mitigated by forced change on first login and email codes for Teacher/Student. |
| W4 | High | HOD/Principal accounts skipped the email code by a hard-coded rule; `/auth/admin-login` issued tokens on password alone. | **Fixed.** Route removed; email codes follow `EmailOtp:RequiredRoles` only. HOD is not in that list by default — see §5. |
| W5 | High | One global login limit (15/min) shared by every user, also used by token refresh: one client could lock everyone out. | **Fixed.** Per-IP limits; refresh has its own budget; proxy hops trusted so the real IP is seen. |
| W6 | High | Any signed-in user (incl. students) could read any class roster with phones, addresses, blood groups, guardians; and teacher attendance. | **Fixed.** Roster: HOD/Teacher. Teacher attendance: HOD. |
| W7 | Medium | Login revealed locked/deactivated accounts to anyone; admin route revealed admin emails. | **Fixed.** Account state only shown after a correct password; unknown accounts take the same time to reject. |
| W8 | Medium | Lockout never reset the failure counter, so the next mistake after a lock re-locked at once. | **Fixed.** |
| W9 | Low | Online payment order creation open to any role. | **Fixed.** HOD/Student only. |
| W10 | Low | Re-approving an admission issued a random password, unlike every other new account. | **Fixed.** Uses the student pattern. |
| W11 | Info | Tokens kept in `localStorage` (audit item SEC-17); admission document upload needs no per-application secret (SEC-10). | **Open** — larger changes, not done here. |

## 3. Black-box testing (live site, from outside)

| Test | Result |
|---|---|
| All private API endpoints without a token | 401 (pass) |
| Garbage / forged `alg:none` token | 401 / blocked by Vercel firewall (pass) |
| Public endpoints | Only `classes` and `academic-years` (needed by the admission form) |
| Security headers (HSTS, X-Frame-Options, nosniff, Referrer-Policy) | Present on site and API (pass) |
| CORS from an unknown origin | No allow header (pass) |
| Malformed JSON / short password | Clean 400 validation errors (pass) |
| Unknown admission reference | Clean 404 (pass) |
| SPA deep links (e.g. `/students`) | 200 (pass) |
| All 18 HOD pages load with live data | pass |

## 4. Responsive testing

Checked every signed-in page at 375 px (phone), 768 px (tablet) and 1280 px (desktop), measuring content that runs off the screen or is cut off inside a box, plus screenshots and the Enroll Student form.

Fixed: notifications panel, modal padding, form grids stacking on phones, class roster / exam subjects / parent report-card tables scroll instead of being cut off, results and fees headers wrap on tablets, header title stays on one line, students page opens in card view on phones (first visit).

## 5. Before deploying

1. Merge the branch; Render and Vercel will redeploy.
2. On first start the backend wipes readable copies of users' own passwords (logged as a warning).
3. To give HOD an email code too: give the HOD account a real inbox, then set `EmailOtp__RequiredRoles=HOD,Teacher,Student` on Render.
4. If audit logs show every request from the same IP, set `ForwardedHeaders__ForwardLimit` on Render (default 2: Vercel → Render).
