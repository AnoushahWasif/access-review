# Test report

Which tests prove each acceptance check in [TESTING.md](TESTING.md#acceptance-checks), and what isn't covered yet. Test names are the method names, so `dotnet test --filter Name~<name>` runs one.

Counts are from CI, 14 Dec 2026: 542 .NET test cases (383 test methods; 51 of them are theories that run several cases each), 153 Vitest tests, and 24 Playwright tests plus 6 screenshot captures. Every CI run uploads the .NET results as TRX (`test-results`), the Playwright HTML report (`playwright-report`) and the screenshots, as artifacts of the run.

## Acceptance checks

.NET tests live in `tests/AccessReview.Tests/`, Vitest tests next to the code in `web/src` and `web/seed`, and Playwright tests in `web/e2e`.

| Check | Proved by |
|-------|-----------|
| **S1, SR5:** `bootstrap-admin` works once | `InvitationTests`: `BootstrapGivesOneSetupLinkThenTheAdminSignsInWithTotp`, `BootstrapIsAuditedWithNoActorAndARefusedRunWritesNothing`, `AnExpiredSetupLinkCanBeReplaced`. The CI smoke test runs it twice against the real stack |
| **S3:** bad people files are refused and nothing is written | `PeopleFileTests`: `ATwoPersonLoopIsReportedOnceAtItsFirstRow`, `AnUnknownManagerIsRefused`, `ALongNameIsCutWithAWarningButALongDepartmentIsRefused` (300 characters). `CsvReaderTests`: `Latin1IsRefusedNotGarbled`, `Utf16WithAByteOrderMarkIsRefusedNotSniffed`, `FiftyThousandRowsAreFineAndOneMoreIsNot` |
| **S3:** more than 20% leaving needs confirm | `PeopleImportTests.MoreThanAFifthLeavingNeedsConfirmAndWritesNothingUntilThen`, `PeopleImportJobTests.TheConfirmFlagTravelsWithTheUpload`. The same rule for systems: `SystemImportTests.RemovingMoreThanAFifthNeedsConfirmAndWritesNoSyncRun` |
| **S4, SR13:** GitHub sync from recorded responses | `GitHubSyncJobTests`: `ARenameKeepsTheAccountAndALeftTeamIsMarkedRemoved`, `AFetchThatFailsOnItsLastPageChangesNoGrantsAndRecordsWhy`. `GitHubOrganisationTests.AFailureOnAnyPageFailsTheWholeFetch` |
| **C1:** one item per grant, nobody reviews their own access, stale systems are named | `CampaignSnapshotJobTests`: `EveryActiveGrantBecomesOneItem`, `ReviewersFollowTheRule`, `AuditorsAreNeverReviewers`, `ASystemWithoutARecentSuccessfulSyncIsNamed`. `SchemaTests.NobodyIsAssignedTheirOwnAccess` (database constraint). `CampaignEndpointTests.AStaleSystemIsNamedAndNothingIsCreated`. 10 `ReviewerRuleTests` |
| **C2, SR6:** who may do what | `AccessMatrixTests.EveryEndpointGivesEveryCallerTheExpectedStatus` (every endpoint × 7 callers). `EndpointInventoryTests.EveryEndpointHasOneMatchingLineInTheAccessMatrix`. `DecisionTests`: `AReviewerSeesOnlyTheirOwnItems`, `AnAuditorCantDecideItemsTheyStillHold`. `BulkKeepTests.OneFlaggedItemFailsTheWholeRequestAndIsNamed`. In a browser: `reviewer.spec.ts` "a reviewer sees only the people on their own team" |
| **System owners:** changed by an Admin, never to an Auditor, and open remediations keep theirs | `SystemEndpointTests`: `ChangingAndClearingTheOwnerAreAuditedWithFromAndTo`, `ABadOwnerChangeIsRefusedAndChangesNothing`, `AnOwnerMustBeAnActiveUserWhoIsntAnAuditor`. `CloseTests.RemediationsGoToTheOwnerAtCloseAndKeepThemAfterAChange` |
| **SR12:** two decisions with the same `If-Match` | `DecisionTests`: `ASecondTabWithTheSameETagGets409AndTheCurrentDecision`, `TwoDecisionsAtTheSameMomentLetExactlyOneThrough`, `WithoutAUsableIfMatchIs428` |
| **C5, SR10:** closing | `CloseTests`: `ADecidedCampaignClosesWithOneRemediationPerRevoke`, `TwoClosesAtTheSameMomentMakeOneSetOfRemediations`, `OpenItemsNeedAReasonAndAreRecordedAsNotReviewed`, `AClosedCampaignIsFrozenForTheAppAndTheDatabase`. `SchemaTests.ClosedCampaignItemsCannotChange` (raw `UPDATE`) |
| **R2:** remediations are verified by the next sync | `VerificationTests.MarkedDoneButStillThereReopensThenVerifiesOnceItIsGone` (CSV) and 7 more. `GitHubSyncJobTests.AFetchThatStillHasTheGrantReopensItsRemediation` (GitHub). `SchemaTests.AVerifiedRemediationIsFinal` |
| **R3, SR14:** evidence | `EvidenceTests`: `ThePackHasEveryFileAndTheManifestHashesMatchThem`, `AFormulaInALoginIsExportedAsText`, `ThirtyDecisionsInAMinuteShowInTheReviewersPace`. `CsvTableTests.FormulaLeadingCellsAreShownAsText` |
| **R3:** people in the evidence can be matched to the audit events | `EvidenceTests.EveryEmailComesWithTheIdTheAuditEventsUse` (items, remediations, and the decided events' actor ids). The pace and reassignment tests check the id columns too |
| **R4, SR11:** the audit chain | `AuditChainTests`: `AnEditedEventIsCaughtAtThatEvent`, `ADeletedEventIsCaughtAtTheOneAfterIt`, `AnEventWithAForgedLinkIsCaught`. `AuditLogTests`: `FiftyConcurrentWritersMakeOneUnbrokenChain`, `TheAppRoleCannotRewriteHistory`. In a browser: "checks the audit chain and finds it intact" |
| **R4:** auditors can tell who acted | `AuditEndpointTests`: `EventsNameTheActorAndAUserTargetByEmail` (a system target sharing a user's id isn't named), `UserIdsInAnEventsDataAreNamedOnlyWhereTheActionHoldsThem`. Vitest: "the actor, and a user the event is about, are named by email" |
| **Dates in the org's time zone** | `OrgCalendarTests` (a date across UTC midnight, daylight saving, only IANA ids). `PeopleImportTests.ALeaversEndDateIsTodayWhereTheOrganisationIs` (Karachi at 02:00, Los Angeles at 19:00). `TimeZoneSettingTests` (the zone reaches web and worker; a bad one stops both). The image job runs the stack with `America/New_York` |
| **No email in the audit log** (#52) | `AuditLogTests.AnEmailFieldAtAnyDepthIsRefusedAndNothingIsWritten` (top level, nested, in a list; a reason that mentions an email is still written). `InvitationTests.IssuingAndAcceptingAreAuditedAndTheTokenNeverIs` (neither the token nor the email). `AuditEndpointTests.AnInvitationIsNamedByTheInvitedEmailThoughTheLogDoesntHoldIt` |
| **SR1:** lockout and one answer for every failure | `AuthTests`: `FiveWrongPasswordsLockOutEvenTheRightOne`, `UnknownEmailWrongPasswordLockedAndDisabledAllLookTheSame`, `SignInIsRateLimitedPerClient` |
| **SR3:** anti-forgery and cookies | `AuthTests`: `StateChangingRequestsNeedTheAntiForgeryToken`, `SignInSetsAHardenedSessionCookie` |
| **SR7:** a disabled user's session ends | `AuthTests.DisablingAUserEndsTheirSessionAtTheNextStampCheck`. `UserManagementTests`: `ADisabledAdminsStillValidSessionCannotChangeAnyone`, `TwoAdminsDisablingEachOtherAtOnceLeaveOneActiveAdmin` |
| **SR15:** secrets stay out of logs and responses | `InvitationTests`: `IssuingAndAcceptingAreAuditedAndTheTokenNeverIs`, `OnlyTheTokensHashIsStored`. `GitHubAppKeyTests.TheKeyNeverPrints`. `MigrateCommandTests.UnreachableDatabaseFailsWithoutLeakingThePassword`. `UserManagementTests.TheListShowsEveryUserAndNoSecrets` |
| **SR16:** the GitHub App asks for read-only access | `GitHubOrganisationTests.TheAppManifestAsksForReadOnlyAccessAndNoWebhook` |
| **SR19:** TOTP reset | `TotpResetTests`: `AResetEndsTheirSessionAndTheLinkEnrolsANewApp`, `AnAdminCannotResetThemselves`, `TheLinkNeedsTheAccountsPasswordAndWrongOnesCount`, `ANewerResetMakesTheOlderLinkUnusable`, `TheCommandResetsAnAdminWhoseKeyNoLongerDecrypts`, `ResetAndEnrolmentAreAuditedWithTheActorAndNoToken` |
| **UI:** the reviewer journey | `reviewer.spec.ts`: keep with a reason, revoke, bulk keep offered only for items without hints. Vitest: `ReviewsPage.test.tsx`, `SignInPage.test.tsx` |
| **UI:** invitations and users | `invitation.spec.ts`: an Admin invites an Admin, who enrols TOTP from the QR page, can't reuse the link, and signs in; then another Admin resets their app and they enrol a new one from the reset link with their password and sign in again. Vitest: `AcceptPage.test.tsx`, `UsersPage.test.tsx` |
| **UI:** accessibility | `accessibility.spec.ts`: axe on 12 pages, with no serious or critical findings allowed |
| **UI:** 375 px and keyboard only | `phone.spec.ts`: no sideways scroll, and an item reached with Tab and revoked with `n` |

## Not covered yet

- **Reordering audit events:** no test only swaps two events. A forged link (an event pointing at the wrong one before it) is caught by `AnEventWithAForgedLinkIsCaught`, which is the same check, but a plain reorder test would say so directly.
- **SR15 as one test:** no single test plants the password, the invitation token and the GitHub key, runs a full journey and scans every log line and response for all three. Each secret is checked where it's used.
- **Performance:** the snapshot, the item list and the evidence export at 1,000 people (TESTING.md, performance checks) haven't been measured. The seed generator can make that company (`--people 1000`).
- **Browsers:** only Chromium. There's no screen-reader testing beyond axe.
