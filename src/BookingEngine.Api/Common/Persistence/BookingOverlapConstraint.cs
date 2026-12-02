namespace BookingEngine.Api.Common.Persistence;

/// <summary>
/// PostgreSQL exclusion constraint that stops two active bookings of the same resource from occupying
/// overlapping time ranges. <c>end_utc</c> already includes the resource's cleanup buffer, and ranges are
/// half-open, so back-to-back bookings are allowed. EF Core cannot model exclusion constraints, so the SQL
/// lives here and is shared by the migration and by test databases created with <c>EnsureCreated</c>.
/// </summary>
public static class BookingOverlapConstraint
{
    public const string Name = "ex_bookings_no_overlap";

    public const string CreateExtensionSql = "CREATE EXTENSION IF NOT EXISTS btree_gist;";

    public const string AddConstraintSql =
        $"""
        ALTER TABLE bookings
        ADD CONSTRAINT {Name}
        EXCLUDE USING gist (
            tenant_id WITH =,
            resource_id WITH =,
            tstzrange(start_utc, end_utc, '[)') WITH &&
        )
        WHERE (status <> 'Cancelled');
        """;

    public const string DropConstraintSql = $"ALTER TABLE bookings DROP CONSTRAINT IF EXISTS {Name};";
}
