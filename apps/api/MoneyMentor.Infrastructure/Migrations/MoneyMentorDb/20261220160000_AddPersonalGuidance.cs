using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MoneyMentor.Infrastructure.Persistence;

namespace MoneyMentor.Infrastructure.Migrations.MoneyMentorDb;

[DbContext(typeof(MoneyMentorDbContext))]
[Migration("20261220160000_AddPersonalGuidance")]
public sealed class AddPersonalGuidance : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE app.personal_guidance (
            profile uuid PRIMARY KEY REFERENCES app.user_profiles("Id") ON DELETE CASCADE,
            reminders jsonb NOT NULL DEFAULT '{}',
            following jsonb NOT NULL DEFAULT '{}',
            installation uuid UNIQUE,
            token_hash text UNIQUE,
            protected_token text,
            learn_from timestamptz,
            zone text,
            due timestamptz
        );
        CREATE INDEX guidance_due ON app.personal_guidance(due) WHERE due IS NOT NULL;
        CREATE TABLE app.log_observations (
            entry uuid PRIMARY KEY REFERENCES app.transactions("Id") ON DELETE CASCADE,
            profile uuid NOT NULL REFERENCES app.personal_guidance(profile) ON DELETE CASCADE,
            zone text NOT NULL,
            logged timestamptz NOT NULL
        );
        CREATE INDEX observations_by_profile ON app.log_observations(profile, logged);

        -- Record provenance only at creation. A later edit cannot turn an import
        -- into an organic log. No provider call or recommendation runs on a save.
        CREATE FUNCTION app.mark_guidance_due() RETURNS trigger LANGUAGE plpgsql AS $$
        DECLARE enrolled app.personal_guidance%ROWTYPE;
        BEGIN
          UPDATE app.personal_guidance SET due = now()
          WHERE profile = NEW."UserProfileId" AND zone IS NOT NULL
          RETURNING * INTO enrolled;
          IF TG_OP = 'INSERT' AND NEW."CreatedAt" >= enrolled.learn_from
            AND NEW."UpdatedByUserProfileId" = NEW."UserProfileId"
            AND NEW."InputMode" IN ('Text','Voice') AND NEW."ExternalReference" IS NULL
            AND NEW."PaymentChannel" IS DISTINCT FROM 'AutoDebit'
            AND (NEW."Kind" = 'Purchase' OR (NEW."Kind" IS NULL AND NEW."Type" = 'Expense'))
          THEN
            INSERT INTO app.log_observations VALUES (NEW."Id", enrolled.profile, enrolled.zone, NEW."CreatedAt");
          END IF;
          RETURN NEW;
        END $$;
        CREATE TRIGGER guidance_changed AFTER INSERT OR UPDATE ON app.transactions
          FOR EACH ROW EXECUTE FUNCTION app.mark_guidance_due();
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TRIGGER guidance_changed ON app.transactions;
        DROP FUNCTION app.mark_guidance_due();
        DROP TABLE app.log_observations, app.personal_guidance;
        """);
}
