/* ============================================================================
   Energy Cal — data integrity audit (SQL Server)
   ----------------------------------------------------------------------------
   Read-only diagnostics. Nothing here modifies data.

   Source of truth : EnergySnapshots (cumulative PZEM counters A/B/C, UTC time)
   Derived data    : EnergyConsumptions (per-row consumption deltas, UTC time)

   All timestamps are UTC. Daily buckets use Iran local time.
   ============================================================================ */

DECLARE @from datetime2 = DATEADD(DAY, -31, SYSUTCDATETIME());  -- change as needed
DECLARE @to   datetime2 = SYSUTCDATETIME();

/* ---------------------------------------------------------------------------
   1) Duplicate snapshots (same device, same timestamp)
      These are the historical cause of double-counted consumption.
   --------------------------------------------------------------------------- */
SELECT 'duplicate snapshots' AS issue, DeviceId, [Timestamp], COUNT(*) AS rows
FROM EnergySnapshots
WHERE [Timestamp] >= @from AND [Timestamp] < @to
GROUP BY DeviceId, [Timestamp]
HAVING COUNT(*) > 1
ORDER BY rows DESC;

/* ---------------------------------------------------------------------------
   2) Duplicate consumption rows (same device, same timestamp)
   --------------------------------------------------------------------------- */
SELECT 'duplicate consumption' AS issue, DeviceId, [Timestamp], COUNT(*) AS rows
FROM EnergyConsumptions
WHERE [Timestamp] >= @from AND [Timestamp] < @to
GROUP BY DeviceId, [Timestamp]
HAVING COUNT(*) > 1
ORDER BY rows DESC;

/* ---------------------------------------------------------------------------
   3) Physically impossible consumption rows
      A PZEM phase tops out near 23 kW, so > 50 kWh/phase in one row is a bug,
      and a negative delta is a computation bug.
   --------------------------------------------------------------------------- */
SELECT TOP (200)
       DeviceId, [Timestamp], DeltaA, DeltaB, DeltaC,
       DeltaA + DeltaB + DeltaC AS TotalKWh
FROM EnergyConsumptions
WHERE [Timestamp] >= @from AND [Timestamp] < @to
  AND (DeltaA < 0 OR DeltaB < 0 OR DeltaC < 0
       OR DeltaA > 50 OR DeltaB > 50 OR DeltaC > 50)
ORDER BY TotalKWh DESC;

/* ---------------------------------------------------------------------------
   4) Counter regressions between consecutive snapshots
      A non-zero negative difference (and not a 32-bit rollover) indicates a
      meter reset, module swap or calibration jump. Live ingestion ignores it;
      this query shows what was discarded.
   --------------------------------------------------------------------------- */
WITH ordered AS (
    SELECT DeviceId, [Timestamp], EnergyA, EnergyB, EnergyC,
           LAG([Timestamp]) OVER (PARTITION BY DeviceId ORDER BY [Timestamp]) AS PrevTs,
           LAG(EnergyA)     OVER (PARTITION BY DeviceId ORDER BY [Timestamp]) AS PrevA,
           LAG(EnergyB)     OVER (PARTITION BY DeviceId ORDER BY [Timestamp]) AS PrevB,
           LAG(EnergyC)     OVER (PARTITION BY DeviceId ORDER BY [Timestamp]) AS PrevC
    FROM EnergySnapshots
    WHERE [Timestamp] >= @from AND [Timestamp] < @to
)
SELECT TOP (200)
       DeviceId, [Timestamp], PrevTs,
       DATEDIFF(SECOND, PrevTs, [Timestamp]) / 3600.0 AS GapHours,
       CAST(EnergyA - PrevA AS decimal(18,3)) AS DeltaA,
       CAST(EnergyB - PrevB AS decimal(18,3)) AS DeltaB,
       CAST(EnergyC - PrevC AS decimal(18,3)) AS DeltaC
FROM ordered
WHERE PrevTs IS NOT NULL
  AND (EnergyA < PrevA OR EnergyB < PrevB OR EnergyC < PrevC)
ORDER BY [Timestamp] DESC;

/* ---------------------------------------------------------------------------
   5) Snapshot-derived total vs stored consumption, per device
      A large gap means the derived rows were corrupted and can be rebuilt with
      POST /api/v2/admin/energy/rebuild (dry-run by default via /audit).
   --------------------------------------------------------------------------- */
WITH s AS (
    SELECT DeviceId,
           MIN(CASE WHEN EnergyA > 0 OR EnergyB > 0 OR EnergyC > 0 THEN [Timestamp] END) AS FirstTs,
           MAX([Timestamp]) AS LastTs,
           MAX(EnergyA) - MIN(EnergyA) + MAX(EnergyB) - MIN(EnergyB)
             + MAX(EnergyC) - MIN(EnergyC) AS SnapshotKWh
    FROM EnergySnapshots
    WHERE [Timestamp] >= @from AND [Timestamp] < @to
    GROUP BY DeviceId
), c AS (
    SELECT DeviceId, SUM(DeltaA + DeltaB + DeltaC) AS StoredKWh, COUNT(*) AS Rows
    FROM EnergyConsumptions
    WHERE [Timestamp] >= @from AND [Timestamp] < @to
    GROUP BY DeviceId
)
SELECT s.DeviceId, s.FirstTs, s.LastTs,
       CAST(ISNULL(s.SnapshotKWh, 0) AS decimal(18,3)) AS SnapshotKWh,
       CAST(ISNULL(c.StoredKWh, 0)   AS decimal(18,3)) AS StoredKWh,
       CAST(ISNULL(c.StoredKWh, 0) - ISNULL(s.SnapshotKWh, 0) AS decimal(18,3)) AS DifferenceKWh,
       ISNULL(c.[Rows], 0) AS ConsumptionRows
FROM s
LEFT JOIN c ON c.DeviceId = s.DeviceId
ORDER BY ABS(ISNULL(c.StoredKWh, 0) - ISNULL(s.SnapshotKWh, 0)) DESC;

/* ---------------------------------------------------------------------------
   6) Daily totals (Iran local day) — the view the dashboard/billing uses.
   --------------------------------------------------------------------------- */
SELECT DeviceId,
       CAST([Timestamp] AT TIME ZONE 'UTC' AT TIME ZONE 'Iran Standard Time' AS date) AS LocalDay,
       CAST(SUM(DeltaA) AS decimal(18,3)) AS KWhA,
       CAST(SUM(DeltaB) AS decimal(18,3)) AS KWhB,
       CAST(SUM(DeltaC) AS decimal(18,3)) AS KWhC,
       CAST(SUM(DeltaA + DeltaB + DeltaC) AS decimal(18,3)) AS TotalKWh
FROM EnergyConsumptions
WHERE [Timestamp] >= @from AND [Timestamp] < @to
GROUP BY DeviceId,
         CAST([Timestamp] AT TIME ZONE 'UTC' AT TIME ZONE 'Iran Standard Time' AS date)
ORDER BY LocalDay DESC, TotalKWh DESC;

/* ---------------------------------------------------------------------------
   7) Gaps in reporting (device silent) — outage visibility.
   --------------------------------------------------------------------------- */
WITH ordered AS (
    SELECT DeviceId, [Timestamp],
           LAG([Timestamp]) OVER (PARTITION BY DeviceId ORDER BY [Timestamp]) AS PrevTs
    FROM EnergySnapshots
    WHERE [Timestamp] >= @from AND [Timestamp] < @to
)
SELECT DeviceId, PrevTs AS GapFrom, [Timestamp] AS GapTo,
       CAST(DATEDIFF(MINUTE, PrevTs, [Timestamp]) AS decimal(18,1)) AS GapMinutes
FROM ordered
WHERE PrevTs IS NOT NULL
  AND DATEDIFF(MINUTE, PrevTs, [Timestamp]) > 30
ORDER BY GapMinutes DESC;

/* ---------------------------------------------------------------------------
   8) CALIBRATION CROSS-CHECK — counter energy vs integrated power
      The billed energy comes from the PZEM cumulative register; the displayed
      power comes from PZEM instantaneous power. If the two were calibrated with
      different factors (e.g. firmware energy ×1.08 but power ×2.10), this ratio
      is far from 1.0 and every invoice is wrong — even though the pipeline is
      internally consistent.

      Interpretation:
        ratio ≈ 1.00            both channels agree
        ratio ≈ 0.50            energy factor is half the power factor
        ratio ≈ 2.10 / 1.08 ≈ 1.94  classic mismatched defaults

      Rows whose sample gap is > 300 s are excluded (outage interpolation).
   --------------------------------------------------------------------------- */
WITH o AS (
    SELECT DeviceId, [Timestamp], TotalPower,
           LAG([Timestamp])  OVER (PARTITION BY DeviceId ORDER BY [Timestamp]) AS PrevTs,
           LAG(TotalPower)   OVER (PARTITION BY DeviceId ORDER BY [Timestamp]) AS PrevW
    FROM EnergySnapshots
    WHERE [Timestamp] >= @from AND [Timestamp] < @to
), integ AS (
    SELECT DeviceId,
           SUM(((ISNULL(PrevW,0) + ISNULL(TotalPower,0)) / 2.0)
               * DATEDIFF(SECOND, PrevTs, [Timestamp]) / 3600000.0) AS KWhFromPower
    FROM o
    WHERE PrevTs IS NOT NULL
      AND DATEDIFF(SECOND, PrevTs, [Timestamp]) BETWEEN 1 AND 300
    GROUP BY DeviceId
), cnt AS (
    SELECT DeviceId, SUM(DeltaA + DeltaB + DeltaC) AS KWhFromCounter
    FROM EnergyConsumptions
    WHERE [Timestamp] >= @from AND [Timestamp] < @to
    GROUP BY DeviceId
)
SELECT i.DeviceId,
       CAST(ISNULL(c.KWhFromCounter, 0) AS decimal(18,3)) AS KWhFromCounter,
       CAST(i.KWhFromPower             AS decimal(18,3)) AS KWhFromPower,
       CAST(ISNULL(c.KWhFromCounter, 0) / NULLIF(i.KWhFromPower, 0) AS decimal(10,4)) AS RatioCounterOverPower,
       CASE
         WHEN i.KWhFromPower < 0.5 THEN 'too little data'
         WHEN ABS(ISNULL(c.KWhFromCounter,0) / NULLIF(i.KWhFromPower,0) - 1.0) <= 0.05 THEN 'OK'
         ELSE '*** CALIBRATION MISMATCH ***'
       END AS Verdict
FROM integ i
LEFT JOIN cnt c ON c.DeviceId = i.DeviceId
ORDER BY ABS(ISNULL(c.KWhFromCounter,0) / NULLIF(i.KWhFromPower,0) - 1.0) DESC;

