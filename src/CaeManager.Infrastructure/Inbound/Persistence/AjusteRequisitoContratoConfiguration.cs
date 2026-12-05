using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// Ajustes por contrato y requisito (capa 5), del Tenant TCE. Los CHECK repiten las invariantes de
/// <see cref="AjusteRequisitoContrato"/>: qué columnas lleva cada clase, las reglas de vigencia, tolerancia y contratación de
/// <see cref="RequisitoPlantillaConfiguration"/>, el N3 de lo incluido y los atributos de plantilla que solo lleva una
/// inclusión (bloqueo de pago, ámbito del documento y criterio). Además de estas FK compuestas, la migración
/// <c>AnadeEsquemaRequisitosB15</c> añade en SQL lo que EF no modela: la FK (<c>TenantId</c>, <c>RequisitoId</c>,
/// <c>NivelOrigenRequisito</c>) con <c>ON UPDATE CASCADE</c>, como en <see cref="ExcepcionRequisitoConfiguration"/>, y las dos
/// restricciones de exclusión que dejan un solo ajuste vigente por clave; <c>RetirarConFechaAjustesYActividadesContrato</c>
/// (B15b-5) las rehace sin contar los anulados y añade el disparador de retirar con fecha.
/// </summary>
public class AjusteRequisitoContratoConfiguration : IEntityTypeConfiguration<AjusteRequisitoContrato>
{
    public void Configure(EntityTypeBuilder<AjusteRequisitoContrato> builder)
    {
        var clase = nameof(AjusteRequisitoContrato.Clase);
        var modificar = nameof(ClaseAjusteRequisito.Modificar);
        var incluir = nameof(ClaseAjusteRequisito.Incluir);
        var modo = nameof(AjusteRequisitoContrato.ModoVigencia);
        var meses = nameof(AjusteRequisitoContrato.VigenciaMeses);
        var tolerancia = nameof(AjusteRequisitoContrato.ToleranciaDias);
        var bloquea = nameof(AjusteRequisitoContrato.BloqueaAcceso);
        var contratacion = nameof(AjusteRequisitoContrato.TiposContratacion);
        var nivel = nameof(AjusteRequisitoContrato.NivelOrigenRequisito);
        var fija = nameof(ModoVigenciaRequisito.Fija);
        var desde = nameof(AjusteRequisitoContrato.VigenteDesde);
        var hasta = nameof(AjusteRequisitoContrato.VigenteHasta);

        builder.ToTable("AjustesRequisitoContrato", t =>
        {
            t.HasCheckConstraint("CK_AjustesRequisitoContrato_Clase", ContratoAccesoConfiguration.EnValoresDe<ClaseAjusteRequisito>(clase));
            t.HasCheckConstraint(
                "CK_AjustesRequisitoContrato_Entidad", ContratoAccesoConfiguration.EnValoresDe<EntidadRequisito>(nameof(AjusteRequisitoContrato.Entidad)));
            t.HasCheckConstraint("CK_AjustesRequisitoContrato_ModoVigencia", ContratoAccesoConfiguration.EnValoresDe<ModoVigenciaRequisito>(modo));
            t.HasCheckConstraint("CK_AjustesRequisitoContrato_NivelOrigen", ContratoAccesoConfiguration.EnValoresDe<NivelExigencia>(nivel));
            // Modificar lleva el requisito; Incluir, el tipo, su sujeto y la máscara de contratación. Nunca los dos.
            t.HasCheckConstraint(
                "CK_AjustesRequisitoContrato_ColumnasSegunClase",
                $"(\"{clase}\" = '{modificar}') = (\"{nameof(AjusteRequisitoContrato.RequisitoId)}\" IS NOT NULL) " +
                $"AND (\"{clase}\" = '{incluir}') = (\"{nameof(AjusteRequisitoContrato.TipoDocumentoId)}\" IS NOT NULL) " +
                $"AND (\"{clase}\" = '{incluir}') = (\"{nameof(AjusteRequisitoContrato.Entidad)}\" IS NOT NULL) " +
                $"AND (\"{clase}\" = '{incluir}') = (\"{contratacion}\" IS NOT NULL)");
            // Lo incluido es un requisito completo y siempre N3 (PB-6).
            t.HasCheckConstraint(
                "CK_AjustesRequisitoContrato_InclusionCompletaN3",
                $"\"{clase}\" <> '{incluir}' OR (\"{modo}\" IS NOT NULL AND \"{bloquea}\" IS NOT NULL " +
                $"AND \"{nivel}\" = '{nameof(NivelExigencia.N3)}')");
            t.HasCheckConstraint(
                "CK_AjustesRequisitoContrato_ModificaAlgo",
                $"\"{clase}\" <> '{modificar}' OR \"{modo}\" IS NOT NULL OR \"{tolerancia}\" IS NOT NULL OR \"{bloquea}\" IS NOT NULL");
            // Con un modo nulo, «= 'Fija'» da NULL y el CHECK pasaría: unos meses sueltos sin modo. IS [NOT] DISTINCT FROM no.
            t.HasCheckConstraint(
                "CK_AjustesRequisitoContrato_VigenciaSiFija",
                $"(\"{modo}\" IS DISTINCT FROM '{fija}' OR \"{meses}\" IS NOT NULL) " +
                $"AND (\"{meses}\" IS NULL OR (\"{modo}\" IS NOT DISTINCT FROM '{fija}' " +
                $"AND \"{meses}\" BETWEEN 1 AND {AtributosRequisito.VigenciaMaximaMeses}))");
            // 0 solo tiene sentido al modificar (quita la tolerancia del requisito); al incluir, el dominio lo guarda como nulo.
            t.HasCheckConstraint(
                "CK_AjustesRequisitoContrato_Tolerancia",
                $"\"{tolerancia}\" IS NULL OR (\"{tolerancia}\" BETWEEN 0 AND {AtributosRequisito.ToleranciaMaximaDias} " +
                $"AND \"{modo}\" IS DISTINCT FROM '{nameof(ModoVigenciaRequisito.SinVencimiento)}' " +
                $"AND (\"{clase}\" = '{modificar}' OR \"{tolerancia}\" >= 1))");
            t.HasCheckConstraint(
                "CK_AjustesRequisitoContrato_TiposContratacion",
                $"\"{contratacion}\" IS NULL OR (\"{contratacion}\" > 0 AND (\"{contratacion}\" & ~{(int)TiposContratacion.Todos}) = 0 " +
                $"AND (\"{nameof(AjusteRequisitoContrato.Entidad)}\" = '{nameof(EntidadRequisito.Trabajador)}' " +
                $"OR \"{contratacion}\" = {(int)TiposContratacion.Todos}))");
            // «Incluir» como plantilla (B-15b, 2026-12-03): el bloqueo de pago y el ámbito del documento van siempre en una
            // inclusión y nunca en una modificación; el criterio, opcional, solo en una inclusión. Migración
            // AnadeAtributosPlantillaAInclusionB15b.
            var bloqueaPago = nameof(AjusteRequisitoContrato.BloqueaPago);
            var ambito = nameof(AjusteRequisitoContrato.AmbitoDocumento);
            t.HasCheckConstraint("CK_AjustesRequisitoContrato_AmbitoDocumento", ContratoAccesoConfiguration.EnValoresDe<AmbitoDocumentoRequisito>(ambito));
            t.HasCheckConstraint(
                "CK_AjustesRequisitoContrato_AtributosDeInclusion",
                $"(\"{clase}\" = '{incluir}') = (\"{bloqueaPago}\" IS NOT NULL) " +
                $"AND (\"{clase}\" = '{incluir}') = (\"{ambito}\" IS NOT NULL) " +
                $"AND (\"{clase}\" = '{incluir}' OR \"{nameof(AjusteRequisitoContrato.Criterio)}\" IS NULL)");
            t.HasCheckConstraint("CK_AjustesRequisitoContrato_Motivo", $"btrim(\"{nameof(AjusteRequisitoContrato.Motivo)}\") <> ''");
            t.HasCheckConstraint("CK_AjustesRequisitoContrato_Vigencia", $"\"{hasta}\" IS NULL OR \"{hasta}\" >= \"{desde}\"");
            // B15b-5: la anulación va completa, con un motivo que no está en blanco. Qué se anula y que lo anulado no cambia lo
            // impone el disparador de la migración RetirarConFechaAjustesYActividadesContrato.
            var anulado = nameof(AjusteRequisitoContrato.AnuladoEnUtc);
            var motivoAnulacion = nameof(AjusteRequisitoContrato.MotivoAnulacion);
            t.HasCheckConstraint(
                "CK_AjustesRequisitoContrato_AnulacionCompleta",
                $"(\"{anulado}\" IS NULL) = (\"{nameof(AjusteRequisitoContrato.AnuladoPorUsuarioId)}\" IS NULL) " +
                $"AND (\"{anulado}\" IS NULL) = (\"{motivoAnulacion}\" IS NULL) " +
                $"AND (\"{motivoAnulacion}\" IS NULL OR btrim(\"{motivoAnulacion}\") <> '')");
        });
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Clase).HasConversion<string>().HasMaxLength(20);
        builder.Property(a => a.Entidad).HasConversion<string>().HasMaxLength(30);
        builder.Property(a => a.NivelOrigenRequisito).HasConversion<string>().HasMaxLength(10);
        builder.Property(a => a.ModoVigencia).HasConversion<string>().HasMaxLength(30);
        // Máscara de bits, entera como RequisitoPlantilla.TiposContratacion.
        builder.Property(a => a.TiposContratacion).HasConversion<int>();
        builder.Property(a => a.Motivo).HasMaxLength(AjusteRequisitoContrato.LongitudMaximaMotivo).IsRequired();
        // Como RequisitoPlantillaConfiguration: el ámbito por nombre y el criterio con el mismo tope.
        builder.Property(a => a.AmbitoDocumento).HasConversion<string>().HasMaxLength(30);
        builder.Property(a => a.Criterio).HasMaxLength(AtributosRequisito.LongitudMaximaCriterio);
        builder.Property(a => a.MotivoAnulacion).HasMaxLength(AjusteRequisitoContrato.LongitudMaximaMotivoAnulacion);

        builder.HasIndex(a => new { a.TenantId, a.ContratoAccesoId, a.RequisitoId });
        builder.HasIndex(a => new { a.TenantId, a.ContratoAccesoId, a.TipoDocumentoId });
        builder.HasIndex(a => new { a.TenantId, a.RequisitoId });
        builder.HasIndex(a => new { a.TenantId, a.TipoDocumentoId });

        builder.HasOne<ContratoAcceso>().WithMany()
            .HasForeignKey(a => new { a.TenantId, a.ContratoAccesoId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<RequisitoPlantilla>().WithMany()
            .HasForeignKey(a => new { a.TenantId, a.RequisitoId })
            .HasPrincipalKey(r => new { r.TenantId, r.Id })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<TipoDocumento>().WithMany()
            .HasForeignKey(a => new { a.TenantId, a.TipoDocumentoId })
            .HasPrincipalKey(t => new { t.TenantId, t.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // Filtro global (soft delete + tenant) centralizado en CaeManagerDbContext.OnModelCreating.
    }
}
