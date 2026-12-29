# Reading PC activity reports

Open **Reports → PC activity**. Select the dates, group, host or account.
Dates and working hours follow the server time zone. The observation
period runs from the first observed start to the last observed end.
Gaps within that period do not count toward the duration.

| Metric | What it measures |
| --- | --- |
| Observation | Overlapping video and non-video intervals count once per host. |
| Video | Only the union of video segments counts. |
| Active window | Foreground time adds up across sessions. |
| User interaction | No data. These observations cannot establish attendance or productivity. |

Two users observed on the same host for the same minute contribute 60 seconds
of host observation, 60 seconds per account and 120 seconds of foreground time.
Accounts are identified by host and session username. Filtering by application
affects foreground intervals while observation time stays separate.

Follow a host or application to inspect the source intervals. Rows marked
**No video** show the application and time range without a player link.
Only video segments count toward the segment total. Missing observations
have an unknown cause.

CSV export requests the report again with current permissions and filters.
Host and account exports use seconds for observation, video and foreground
time. If the request fails, the browser does not create a file.

Migration 36 triggers a summary rebuild. Check the pending count before
comparing reports. Late uploads and deletions can change totals. On daylight
saving transition days the daily summary uses the offset at midday. Inspect
the UTC boundaries in the source rows when the distinction matters.

[Русская версия](report-drilldown.md)
