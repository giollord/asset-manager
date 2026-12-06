## MODIFIED Requirements

### Requirement: Background processing and progress
AI work SHALL run in a background queue. The queue SHALL show visible progress, SHALL be cancellable, and SHALL resume after an app restart. AI work SHALL NOT block browsing or search. A resumed AI job SHALL continue with the assets still waiting for enrichment. It SHALL NOT enrich again the assets it finished before the restart, and its done count SHALL include them.

#### Scenario: Resume after restart
- **WHEN** the app is closed while 500 assets are pending enrichment
- **THEN** enrichment of the remaining assets continues after the next start

#### Scenario: Re-enrichment resumed partway
- **WHEN** a re-enrich job of 57,258 assets has enriched 38,500 of them and the app is closed and started again
- **THEN** the resumed job shows 38,500 / 57,258 done, sends AI requests only for the remaining 18,758 assets, and the 38,500 keep their results

#### Scenario: Resumed twice
- **WHEN** the app is restarted twice while the same AI job runs
- **THEN** each resume starts from the assets still pending at that moment, and no asset is enriched more than once by that job
