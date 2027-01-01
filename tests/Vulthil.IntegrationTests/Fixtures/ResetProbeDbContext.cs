using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

namespace Vulthil.IntegrationTests.Fixtures;

/// <summary>
/// The context of the database reset tests. Its migration creates the same tables on PostgreSQL, SQL Server and MySQL and
/// inserts fixed data, as an application does with its countries or roles.
/// </summary>
public sealed class ResetProbeDbContext(DbContextOptions<ResetProbeDbContext> options) : DbContext(options)
{
    /// <summary>
    /// The schema of the second <c>Countries</c> table, which only PostgreSQL and SQL Server have.
    /// </summary>
    public const string LookupSchema = "lookup";

    public DbSet<Continent> Continents => Set<Continent>();

    public DbSet<Country> Countries => Set<Country>();

    public DbSet<Customer> Customers => Set<Customer>();

    public sealed class Continent
    {
        public int Id { get; set; }

        public required string Name { get; set; }
    }

    public sealed class Country
    {
        public int Id { get; set; }

        public required string Name { get; set; }

        public int ContinentId { get; set; }
    }

    public sealed class Customer
    {
        public int Id { get; set; }

        public required string Name { get; set; }

        public int CountryId { get; set; }
    }

    [DbContext(typeof(ResetProbeDbContext))]
    [Migration("20261230000000_Initial")]
    public sealed class Initial : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                "Continents",
                table => new
                {
                    Id = table.Column<int>()
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn)
                        .Annotation("SqlServer:Identity", "1, 1")
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    Name = table.Column<string>(maxLength: 50),
                },
                constraints: table => table.PrimaryKey("PK_Continents", continent => continent.Id));

            migrationBuilder.CreateTable(
                "Countries",
                table => new
                {
                    Id = table.Column<int>()
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn)
                        .Annotation("SqlServer:Identity", "1, 1")
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    Name = table.Column<string>(maxLength: 50),
                    ContinentId = table.Column<int>(),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Countries", country => country.Id);
                    table.ForeignKey("FK_Countries_Continents", country => country.ContinentId, "Continents", "Id", onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                "Customers",
                table => new
                {
                    Id = table.Column<int>()
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn)
                        .Annotation("SqlServer:Identity", "1, 1")
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    Name = table.Column<string>(maxLength: 50),
                    CountryId = table.Column<int>(),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Customers", customer => customer.Id);
                    table.ForeignKey("FK_Customers_Countries", customer => customer.CountryId, "Countries", "Id", onDelete: ReferentialAction.Cascade);
                });

            var isMySql = ActiveProvider?.Contains("MySql", StringComparison.Ordinal) == true;
            var quote = isMySql ? '`' : '"';
            migrationBuilder.Sql($"INSERT INTO {quote}Continents{quote} ({quote}Name{quote}) VALUES ('Europe')");
            migrationBuilder.Sql($"INSERT INTO {quote}Countries{quote} ({quote}Name{quote}, {quote}ContinentId{quote}) VALUES ('Denmark', 1), ('Sweden', 1)");

            if (isMySql)
            {
                return;
            }

            migrationBuilder.EnsureSchema(LookupSchema);
            migrationBuilder.CreateTable(
                "Countries",
                table => new { Name = table.Column<string>(maxLength: 50) },
                LookupSchema,
                table => table.PrimaryKey("PK_LookupCountries", country => country.Name));
            migrationBuilder.Sql($"""INSERT INTO "{LookupSchema}"."Countries" ("Name") VALUES ('Norway')""");
        }
    }
}
