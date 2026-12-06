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

## ADDED Requirements

### Requirement: Pack summaries after import
The user SHALL be able to run the AI pack pass ("Pack summary only" on import) for catalog sources that have no pack summary yet (no description), without the item pass for their assets. It SHALL be offered for all such sources at once, and for one source with its nested sources. It SHALL write what the import's pack pass writes: the source's description, license, links and notes, and the pack tags and styles its assets inherit. It SHALL NOT change the assets' AI enrichment status.

#### Scenario: Summarize sources imported without AI
- **WHEN** three sources were imported with "No AI", one source already has a description, and the user chooses "Summarize sources with AI"
- **THEN** one AI job runs the pack pass for the three sources only, each gets a description and its assets get the pack tags, and the assets stay "not enriched"

#### Scenario: One source and its nested sources
- **WHEN** the user chooses "Summarize with AI" on an archive source without a description that holds a nested package without one
- **THEN** the job runs the pack pass for the archive and the nested package, and for no other source

#### Scenario: Nothing left to summarize
- **WHEN** every source with assets has a description
- **THEN** the action is not offered

### Requirement: Pack summary job
Pack summaries after import SHALL run as a background AI job that can be cancelled. A resumed job SHALL continue with the sources still without a summary and count the others as done. A failed request SHALL fail only its source. Without a usable AI model the job SHALL NOT start, and the app SHALL say why.

#### Scenario: Resumed after restart
- **WHEN** the app is closed after the job summarized 4 of 10 sources, and started again
- **THEN** the job shows 4 / 10 done and sends pack requests only for the other 6 sources

#### Scenario: No model
- **WHEN** no AI model is installed and the user asks for pack summaries
- **THEN** no job starts and the app says that an AI model is needed
