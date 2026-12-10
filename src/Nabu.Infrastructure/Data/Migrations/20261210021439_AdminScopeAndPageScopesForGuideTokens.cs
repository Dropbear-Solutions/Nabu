using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <summary>
    /// SEC-08 (ADR 0084): the admin scope is stored as <c>admin</c>, its name in the brief, instead of
    /// <c>workspace:admin</c>. The guide scopes no longer reach pages, so tokens and keys made with <c>guides:read</c>
    /// or <c>guides:write</c> are given <c>pages:read</c> or <c>pages:write</c> as well: they keep everything they
    /// could do. Nothing is removed. The API tokens table is small, so this runs in the migration.
    /// </summary>
    public partial class AdminScopeAndPageScopesForGuideTokens : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE [ApiTokens] SET [Scopes] = LTRIM(RTRIM(REPLACE(' ' + [Scopes] + ' ', ' workspace:admin ', ' admin ')))
                WHERE ' ' + [Scopes] + ' ' LIKE '% workspace:admin %';
                UPDATE [ApiTokens] SET [Scopes] = [Scopes] + ' pages:read'
                WHERE ' ' + [Scopes] + ' ' LIKE '% guides:read %' AND ' ' + [Scopes] + ' ' NOT LIKE '% pages:read %';
                UPDATE [ApiTokens] SET [Scopes] = [Scopes] + ' pages:write'
                WHERE ' ' + [Scopes] + ' ' LIKE '% guides:write %' AND ' ' + [Scopes] + ' ' NOT LIKE '% pages:write %';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The former name, which older versions know. The page scopes stay: older versions know them too.
            migrationBuilder.Sql("""
                UPDATE [ApiTokens] SET [Scopes] = LTRIM(RTRIM(REPLACE(' ' + [Scopes] + ' ', ' admin ', ' workspace:admin ')))
                WHERE ' ' + [Scopes] + ' ' LIKE '% admin %';
                """);
        }
    }
}
