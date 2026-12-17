using System.Text.Json;
using CaeManager.Domain.Inbound.InformacionCentro;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class CuestionarioInduccionCentroConfiguration : IEntityTypeConfiguration<CuestionarioInduccionCentro>
{
    public void Configure(EntityTypeBuilder<CuestionarioInduccionCentro> builder)
    {
        builder.ToTable("CuestionariosInduccionCentro", t =>
        {
            t.HasCheckConstraint("CK_CuestionarioInduccion_Revision",
                "\"Revision\" > 0 AND (\"Revision\" = 1) = (\"AnteriorId\" IS NULL)");
            t.HasCheckConstraint("CK_CuestionarioInduccion_Nota", "\"NotaMinimaPorcentaje\" BETWEEN 1 AND 100");
            t.HasCheckConstraint("CK_CuestionarioInduccion_Preguntas",
                "jsonb_typeof(\"Preguntas\") = 'array' AND jsonb_array_length(\"Preguntas\") BETWEEN 1 AND 100");
        });
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.HasOne<VersionInformacionCentro>().WithMany()
            .HasForeignKey(c => new { c.TenantId, c.VersionInformacionId })
            .HasPrincipalKey(v => new { v.TenantId, v.Id })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(c => new { c.TenantId, c.VersionInformacionId, c.Revision })
            .IsUnique().HasDatabaseName("UX_CuestionarioInduccion_Revision");
        // El dominio solo entrega listas inmutables y las revisiones son de solo inserción.
        builder.Property(c => c.Preguntas).HasColumnType("jsonb").HasConversion(
            p => JsonSerializer.Serialize(p, (JsonSerializerOptions?)null),
            json => LeerPreguntas(json),
            new ValueComparer<IReadOnlyList<PreguntaInduccion>>(
                (a, b) => ReferenceEquals(a, b), p => p.GetHashCode(), p => p));
    }

    private static IReadOnlyList<PreguntaInduccion> LeerPreguntas(string json) =>
        Array.AsReadOnly(JsonSerializer.Deserialize<PreguntaInduccion[]>(json)!
            .Select(p => p with { Opciones = Array.AsReadOnly(p.Opciones.ToArray()) }).ToArray());
}
