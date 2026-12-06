## MODIFIED Requirements

### Requirement: AI enrichment queue progress
The app SHALL show the overall AI queue with:
- the pending item count
- the processing rate (items per minute)
- an estimated time to drain the queue
- the counts of items completed and failed in the current run

The user SHALL be able to pause, resume and cancel the queue. The queue's numbers SHALL agree with the AI jobs on the Jobs page: the pending count SHALL equal the sum of the AI jobs' remaining items plus the pending assets that no AI job covers. The completed and failed counts SHALL equal the sums over the AI jobs of the current run, including the work they did before a restart.

#### Scenario: Queue overview
- **WHEN** 5,000 assets await enrichment
- **THEN** the Jobs page shows 5,000 pending, the current rate and an estimated completion time

#### Scenario: Pause and resume
- **WHEN** the user pauses the AI queue and later resumes it
- **THEN** no AI requests are made while it is paused, and processing continues from the remaining items after resume

#### Scenario: Queue matches the job
- **WHEN** one AI job of 57,258 assets is running with 38,500 done and 2 failed, and no other asset is pending
- **THEN** the AI queue shows 18,756 pending and 38,500 done, 2 failed, and the job shows 38,502 / 57,258

#### Scenario: Numbers after a restart
- **WHEN** the app is restarted while that job runs
- **THEN** the queue and the job still show the same done, failed and pending numbers as before the restart

## ADDED Requirements

### Requirement: Pending assets without an AI job
Assets waiting for AI enrichment that no pending or running AI job will process SHALL be shown in the AI queue panel as a separate count, "waiting without a job". The panel SHALL offer two actions for them: "Enrich now", which starts an AI job for exactly those assets, and "Clear", which marks them "not enriched".

#### Scenario: Leftover pending assets
- **WHEN** 300 assets are pending enrichment and no AI job is pending or running
- **THEN** the AI queue shows "300 waiting without a job" with "Enrich now" and "Clear"

#### Scenario: Enrich now
- **WHEN** the user chooses "Enrich now"
- **THEN** one AI job for those 300 assets starts, and the "waiting without a job" count goes to 0

#### Scenario: Clear
- **WHEN** the user chooses "Clear"
- **THEN** those 300 assets are marked "not enriched", and the pending count goes down by 300
