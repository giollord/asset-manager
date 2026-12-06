## ADDED Requirements

### Requirement: Cancelling a backup
A running backup job SHALL stop within 2 seconds of being cancelled. A cancelled backup SHALL leave no backup or temporary file behind and SHALL NOT delete older backups.

#### Scenario: Cancel a large backup
- **WHEN** the user cancels a backup of a 2.3 GB catalog halfway through
- **THEN** the job shows as cancelled within 2 seconds, and the backup folder holds no new `.amdb` or `.tmp` file

### Requirement: Backup progress and speed
A backup job SHALL show the bytes copied out of the total, with a percentage and time left. Copying SHALL run at close to the drive's sequential copy speed. It SHALL keep yielding to the window's own disk reads (see job-progress "Window stays responsive during background jobs").

#### Scenario: Progress shown
- **WHEN** a backup of a 2.3 GB catalog runs
- **THEN** the job shows "1.1 GB / 2.3 GB", a percentage and an estimated time left, updated as it copies

#### Scenario: Copy speed
- **WHEN** the catalog and the backup folder are on a drive that copies files at 100 MB/s and no other job is writing
- **THEN** a 2.3 GB backup finishes in well under a minute

### Requirement: One backup at a time
At most one backup job SHALL be pending or running at a time. Asking for a backup while one is pending or running SHALL NOT start another. A manual request SHALL turn a pending automatic one into a manual one. A backup interrupted by closing the app SHALL NOT resume at the next start; the startup schedule SHALL decide again whether one is due.

#### Scenario: Back up now twice
- **WHEN** the user presses "Back up now" while a backup is running
- **THEN** no second backup job is created, and the user is told that a backup is already running

#### Scenario: Restart during a backup
- **WHEN** the app is closed during an automatic backup and started again
- **THEN** the interrupted job is listed as cancelled ("interrupted"), and at most one new backup runs, and only if the schedule says one is due

### Requirement: Leftover temporary files removed
At startup and before each backup, temporary files left in the backup folder by an interrupted backup of this catalog (`.tmp` and its journal) SHALL be deleted. They SHALL NOT be listed as backups.

#### Scenario: Crash during a backup
- **WHEN** the app was killed during a backup, leaving `catalog-20261206-134912-auto.amdb.tmp` and its `-journal` file
- **THEN** both files are gone after the next start, and the backup list does not show them
