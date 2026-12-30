// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// The compiled model snapshot <c>dotnet ef migrations add</c> writes for <c>EarlierTaContext</c>, as an earlier release
/// mapped it: the id <c>Ta</c> a complex type holding <c>Value</c>. A snapshot maps every complex type as a property bag
/// named after its CLR type, so a diff from it sees no id's CLR type (#2518, round 9).
/// </summary>
internal sealed class EarlierTaSnapshot : ModelSnapshot {
  protected override void BuildModel(ModelBuilder modelBuilder) {
    modelBuilder
      .HasAnnotation("ProductVersion", "10.0.15")
      .HasAnnotation("Relational:MaxIdentifierLength", 63);

    modelBuilder.UseIdentityByDefaultColumns();

    modelBuilder.Entity("Whizbang.Data.EFCore.Postgres.Tests.Perspectives.WhizbangIdEntityColumnTests+TaLeg", b => {
      b.Property<Guid>("Id")
        .ValueGeneratedOnAdd()
        .HasColumnType("uuid");

      b.ComplexProperty<Dictionary<string, object>>("Route",
        "Whizbang.Data.EFCore.Postgres.Tests.Perspectives.WhizbangIdEntityColumnTests+TaLeg.Route#TaRoute", b1 => {
          b1.IsRequired();

          b1.ComplexProperty<Dictionary<string, object>>("Ta",
            "Whizbang.Data.EFCore.Postgres.Tests.Perspectives.WhizbangIdEntityColumnTests+TaLeg.Route#TaRoute.Ta#TestOrderId", b2 => {
              b2.IsRequired();

              b2.Property<Guid>("Value")
                .HasColumnType("uuid");
            });
        });

      b.HasKey("Id");

      b.ToTable("legs");
    });
  }
}

/// <summary>
/// The compiled model snapshot for <c>PriceContext</c>: a value object <c>Money { Value, Currency }</c> that is not a
/// strongly-typed id.
/// </summary>
internal sealed class PriceSnapshot : ModelSnapshot {
  protected override void BuildModel(ModelBuilder modelBuilder) {
    modelBuilder
      .HasAnnotation("ProductVersion", "10.0.15")
      .HasAnnotation("Relational:MaxIdentifierLength", 63);

    modelBuilder.UseIdentityByDefaultColumns();

    modelBuilder.Entity("Whizbang.Data.EFCore.Postgres.Tests.Perspectives.WhizbangIdEntityColumnTests+PricedItem", b => {
      b.Property<Guid>("Id")
        .ValueGeneratedOnAdd()
        .HasColumnType("uuid");

      b.ComplexProperty<Dictionary<string, object>>("Price",
        "Whizbang.Data.EFCore.Postgres.Tests.Perspectives.WhizbangIdEntityColumnTests+PricedItem.Price#Money", b1 => {
          b1.IsRequired();

          b1.Property<string>("Currency")
            .IsRequired()
            .HasColumnType("text");

          b1.Property<decimal>("Value")
            .HasColumnType("numeric");
        });

      b.HasKey("Id");

      b.ToTable("items");
    });
  }
}

/// <summary>
/// Round 10: <c>Route { Ta, Tb }</c> from a snapshot whose <c>Tb</c> id type, <c>GoneId</c>, has since been deleted, so no
/// registered or current type has its name.
/// </summary>
internal sealed class GoneIdTypeSnapshot : ModelSnapshot {
  protected override void BuildModel(ModelBuilder modelBuilder) {
    modelBuilder
      .HasAnnotation("ProductVersion", "10.0.15")
      .HasAnnotation("Relational:MaxIdentifierLength", 63);

    modelBuilder.UseIdentityByDefaultColumns();

    modelBuilder.Entity("Whizbang.Data.EFCore.Postgres.Tests.Perspectives.WhizbangIdEntityColumnTests+TaLeg", b => {
      b.Property<Guid>("Id")
        .ValueGeneratedOnAdd()
        .HasColumnType("uuid");

      b.ComplexProperty<Dictionary<string, object>>("Route",
        "Whizbang.Data.EFCore.Postgres.Tests.Perspectives.WhizbangIdEntityColumnTests+TaLeg.Route#TaRoute", b1 => {
          b1.IsRequired();

          b1.ComplexProperty<Dictionary<string, object>>("Ta",
            "Whizbang.Data.EFCore.Postgres.Tests.Perspectives.WhizbangIdEntityColumnTests+TaLeg.Route#TaRoute.Ta#TestOrderId", b2 => {
              b2.IsRequired();

              b2.Property<Guid>("Value")
                .HasColumnType("uuid");
            });

          b1.ComplexProperty<Dictionary<string, object>>("Tb",
            "Whizbang.Data.EFCore.Postgres.Tests.Perspectives.WhizbangIdEntityColumnTests+TaLeg.Route#TaRoute.Tb#GoneId", b2 => {
              b2.IsRequired();

              b2.Property<Guid>("Value")
                .HasColumnType("uuid");
            });
        });

      b.HasKey("Id");

      b.ToTable("legs");
    });
  }
}

/// <summary>
/// Round 10: <c>Route { From, FromHub }</c> from a snapshot taken when their id type was <c>OldOrderId</c>, since renamed
/// to <c>TestOrderId</c>.
/// </summary>
internal sealed class RenamedIdTypeSnapshot : ModelSnapshot {
  protected override void BuildModel(ModelBuilder modelBuilder) {
    modelBuilder
      .HasAnnotation("ProductVersion", "10.0.15")
      .HasAnnotation("Relational:MaxIdentifierLength", 63);

    modelBuilder.UseIdentityByDefaultColumns();

    modelBuilder.Entity("Whizbang.Data.EFCore.Postgres.Tests.Perspectives.WhizbangIdEntityColumnTests+Leg", b => {
      b.Property<Guid>("Id")
        .ValueGeneratedOnAdd()
        .HasColumnType("uuid");

      b.ComplexProperty<Dictionary<string, object>>("Route",
        "Whizbang.Data.EFCore.Postgres.Tests.Perspectives.WhizbangIdEntityColumnTests+Leg.Route#Route", b1 => {
          b1.IsRequired();

          b1.ComplexProperty<Dictionary<string, object>>("From",
            "Whizbang.Data.EFCore.Postgres.Tests.Perspectives.WhizbangIdEntityColumnTests+Leg.Route#Route.From#OldOrderId", b2 => {
              b2.IsRequired();

              b2.Property<Guid>("Value")
                .HasColumnType("uuid");
            });

          b1.ComplexProperty<Dictionary<string, object>>("FromHub",
            "Whizbang.Data.EFCore.Postgres.Tests.Perspectives.WhizbangIdEntityColumnTests+Leg.Route#Route.FromHub#OldOrderId", b2 => {
              b2.IsRequired();

              b2.Property<Guid>("Value")
                .HasColumnType("uuid");
            });
        });

      b.HasKey("Id");

      b.ToTable("legs");
    });
  }
}

/// <summary>
/// Round 10: a value object of the application's own, <c>{ string Value }</c>, whose short name, <c>TestOrderId</c>, is
/// also a strongly-typed id's.
/// </summary>
internal sealed class NamesakeValueObjectSnapshot : ModelSnapshot {
  protected override void BuildModel(ModelBuilder modelBuilder) {
    modelBuilder
      .HasAnnotation("ProductVersion", "10.0.15")
      .HasAnnotation("Relational:MaxIdentifierLength", 63);

    modelBuilder.UseIdentityByDefaultColumns();

    modelBuilder.Entity("Whizbang.Data.EFCore.Postgres.Tests.Perspectives.WhizbangIdEntityColumnTests+TaggedItem", b => {
      b.Property<Guid>("Id")
        .ValueGeneratedOnAdd()
        .HasColumnType("uuid");

      b.ComplexProperty<Dictionary<string, object>>("Tag",
        "Whizbang.Data.EFCore.Postgres.Tests.Perspectives.WhizbangIdEntityColumnTests+TaggedItem.Tag#TestOrderId", b1 => {
          b1.IsRequired();

          b1.Property<string>("Value")
            .IsRequired()
            .HasColumnType("text");
        });

      b.HasKey("Id");

      b.ToTable("tagged");
    });
  }
}

/// <summary>
/// #2717: <c>Route</c> from a snapshot, holding a complex type of one <c>{ Guid Value }</c> per member, each in the column
/// given: a strongly-typed id, or a value object of the application's own stored the same way, which a snapshot cannot
/// tell apart.
/// </summary>
internal sealed class RouteSnapshot(params (string Member, string Column)[] members) : ModelSnapshot {
  protected override void BuildModel(ModelBuilder modelBuilder) {
    modelBuilder
      .HasAnnotation("ProductVersion", "10.0.15")
      .HasAnnotation("Relational:MaxIdentifierLength", 63);

    modelBuilder.UseIdentityByDefaultColumns();

    modelBuilder.Entity("Whizbang.Data.EFCore.Postgres.Tests.Perspectives.WhizbangIdEntityColumnTests+TaLeg", b => {
      b.Property<Guid>("Id")
        .ValueGeneratedOnAdd()
        .HasColumnType("uuid");

      b.ComplexProperty<Dictionary<string, object>>("Route",
        "Whizbang.Data.EFCore.Postgres.Tests.Perspectives.WhizbangIdEntityColumnTests+TaLeg.Route#TaRoute", b1 => {
          b1.IsRequired();

          foreach (var (member, column) in members) {
            b1.ComplexProperty<Dictionary<string, object>>(member,
              $"Whizbang.Data.EFCore.Postgres.Tests.Perspectives.WhizbangIdEntityColumnTests+TaLeg.Route#TaRoute.{member}#TestOrderId", b2 => {
                b2.IsRequired();

                b2.Property<Guid>("Value")
                  .HasColumnName(column)
                  .HasColumnType("uuid");
              });
          }
        });

      b.HasKey("Id");

      b.ToTable("legs");
    });
  }
}
