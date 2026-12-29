using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Vehiculos;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Persistence.Configurations;

public class DocumentoConfiguration : IEntityTypeConfiguration<Documento>
{
    public void Configure(EntityTypeBuilder<Documento> builder)
    {
        // DCR-19: CK_Documentos_PropietarioXor existe en PostgreSQL desde la
        // migración RendimientoBusquedasYCheckXorDocumento (2026-08-01), pero
        // solo en SQL crudo — el modelo EF no la conocía, así que el
        // ModelSnapshot no la incluía. Declararla aquí, con el mismo nombre y
        // la misma expresión que la constraint viva, es lo que hace que
        // "dotnet ef migrations has-pending-model-changes" y una futura
        // reconfiguración accidental de esta tabla no puedan perderla en
        // silencio. La migración que alinea el modelo con la base
        // (AlinearModeloConCheckXorDocumentoExistente) no vuelve a crearla
        // desde cero: la recrea de forma idempotente porque ya existe en toda
        // base que haya aplicado la migración de agosto.
        //
        // CK_Documentos_EstadoVigenciaCoherente: la fecha de vencimiento existe
        // si y solo si el estado es VenceEnFecha (2). Sin ella, una fecha nula
        // volvería a poder significar dos cosas —«no caduca» (1) y «sin
        // confirmar» (0)— según quién escribiera la fila.
        builder.ToTable("Documentos", t =>
        {
            t.HasCheckConstraint(
                "CK_Documentos_PropietarioXor",
                "num_nonnulls(\"TrabajadorId\", \"ClienteId\", \"EmpresaId\", \"VehiculoId\", \"ProyectoId\") = 1");
            t.HasCheckConstraint(
                "CK_Documentos_EstadoVigenciaCoherente",
                "(\"EstadoVigencia\" = 2 AND \"FechaVencimiento\" IS NOT NULL) OR " +
                "(\"EstadoVigencia\" IN (0, 1) AND \"FechaVencimiento\" IS NULL)");
            // Sustitución (documento efectivo, PR 1): las tres columnas se informan juntas o ninguna, el
            // motivo es uno de los tres valores del enum (ordinales congelados) y un documento no se
            // sustituye a sí mismo. El mismo Tenant propietario lo impone la FK compuesta de más abajo.
            t.HasCheckConstraint(
                "CK_Documentos_SustitucionCoherente",
                "num_nonnulls(\"SustituidoPorDocumentoId\", \"SustituidoEnUtc\", \"MotivoSustitucion\") IN (0, 3) AND " +
                "(\"MotivoSustitucion\" IS NULL OR \"MotivoSustitucion\" IN (1, 2, 3))");
            t.HasCheckConstraint(
                "CK_Documentos_NoSeSustituyeASiMismo",
                "\"SustituidoPorDocumentoId\" IS DISTINCT FROM \"Id\"");
            // Destinatario de un documento específico de Inbound (CA-17): un Centro no va sin su Tenant TCE, ese Tenant no
            // es el propietario y solo lo llevan los titulares que lee un Tenant TCE.
            t.HasCheckConstraint(
                "CK_Documentos_DestinatarioCoherente",
                "(\"DestinatarioTenantTceId\" IS NULL AND \"DestinatarioCentroTceId\" IS NULL) OR " +
                "(\"DestinatarioTenantTceId\" IS NOT NULL AND \"DestinatarioTenantTceId\" <> \"TenantId\" AND " +
                "num_nonnulls(\"TrabajadorId\", \"EmpresaId\") = 1)");
            // Temporal: todo documento es general mientras la subida de específicos siga cerrada. La retira quien la abra.
            t.HasCheckConstraint(
                "CK_Documentos_TodosGenerales",
                "\"DestinatarioTenantTceId\" IS NULL");
        });
        builder.HasKey(d => d.Id);

        // Vigencia: dos columnas, porque son dos datos. La propiedad Vigencia
        // que las une es una vista de solo lectura que valida la coherencia al
        // leer, no una tercera columna.
        builder.Property(d => d.EstadoVigencia).HasConversion<int>();
        // Durante el relevo solo el código que sabe compensar una firma rechazada solicita el cotejo.
        builder.Property<bool?>("ComprobarCondicionesInbound");
        builder.Ignore(d => d.Vigencia);

        builder.Property(d => d.MotivoSustitucion).HasConversion<int?>();

        // Autor de la versión (preparación de D-12): dos uuid que admiten nulo, sin FK a AspNetUsers a propósito.
        // El usuario puede ser de otro Tenant (un Gestor CAE de un Operador CAE externo) y su cuenta se anonimiza;
        // una FK obligaría a borrar en cascada o a bloquear la anonimización. Las filas anteriores quedan en null.
        builder.Property(d => d.SubidoPorUsuarioId).IsRequired(false);
        builder.Property(d => d.SubidoPorActorRealUsuarioId).IsRequired(false);

        // Sin FK: son identificadores de otro Tenant, como los de AsignacionTrabajadorContratoAcceso. Se fijan en el alta.
        builder.Property(d => d.DestinatarioTenantTceId).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
        builder.Property(d => d.DestinatarioCentroTceId).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
        builder.Ignore(d => d.Destinatario);

        builder.Property(d => d.ArchivoUrl).HasMaxLength(Documento.LongitudMaximaArchivoUrl);
        builder.Property(d => d.Comentarios).HasMaxLength(Documento.LongitudMaximaComentarios);

        // Datos adicionales del catálogo aprobado el 2026-10-17. El rango de Horas (1–999) lo guarda también la base,
        // no solo el dominio. Nivel como cadena, igual que el resto de enums persistidos de la casa.
        builder.Property(d => d.Nivel).HasConversion<string>().HasMaxLength(20);
        builder.ToTable(t => t.HasCheckConstraint(
            "CK_Documentos_HorasEnRango",
            $"\"Horas\" IS NULL OR (\"Horas\" >= {Documento.HorasMinimas} AND \"Horas\" <= {Documento.HorasMaximas})"));

        // Perfilado con datos sintéticos a escala (20 tenants, ~24k Documentos,
        // EXPLAIN (ANALYZE, BUFFERS) real — auditoría Módulo 8, 2026-08-31):
        // estos cinco SÍ se usan, y solo para el punto de escritura "¿ya existe
        // un Documento de este tipo para este propietario?" (ver
        // ActualizarDocumentoDesdeAdjuntoCommand) — sin el índice, esa consulta
        // cae a (TenantId, OwnerId) y filtra TipoDocumentoId como residual:
        // ~7x más buffers y ~7x más lenta, medido. El listado paginado
        // (ObtenerDocumentosQuery) NUNCA los usa — solo filtra por el
        // propietario, nunca por TipoDocumentoId, así que ese índice no le
        // aporta nada.
        //
        // Deliberadamente SIN TenantId de prefijo, y no por descuido: el
        // propietario (un Guid, único por sí solo) no gana
        // selectividad real al anteponerle el tenant, y el EXPLAIN con y sin
        // TenantId da el mismo plan y coste — anteponerlo aquí solo aumentaría
        // el tamaño del índice sin beneficio medido. La recomendación genérica
        // "todo índice debe empezar por TenantId" no es universal; aquí la
        // evidencia real la contradice.
        builder.HasIndex(d => new { d.TrabajadorId, d.TipoDocumentoId });
        builder.HasIndex(d => new { d.ClienteId, d.TipoDocumentoId });
        builder.HasIndex(d => new { d.EmpresaId, d.TipoDocumentoId });
        builder.HasIndex(d => new { d.VehiculoId, d.TipoDocumentoId });
        builder.HasIndex(d => new { d.ProyectoId, d.TipoDocumentoId });
        // Los específicos de Inbound son pocos: sin él, app_inbound_tec_documentos_para_otro recorrería todos los Documentos del
        // Tenant una vez por contrato.
        builder.HasIndex(d => new { d.TenantId, d.DestinatarioTenantTceId }).HasFilter("\"DestinatarioTenantTceId\" IS NOT NULL");

        // FKs reales del propietario polimórfico — ver P0-1 de
        // Project-Hydra-Negocio/MATURITY_REVIEW.md. Documento tiene exactamente un
        // propietario informado de los cinco (ver Documento.DeTrabajador/
        // DeCliente/DeEmpresa/DeVehiculo/DeProyecto); con las otras cuatro
        // columnas en null, Postgres no comprueba esas FKs (MATCH SIMPLE) —
        // solo se valida la del propietario real.
        builder.HasOne<Trabajador>().WithMany()
            .HasForeignKey(d => new { d.TenantId, d.TrabajadorId })
            .HasPrincipalKey(t => new { t.TenantId, t.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // F3b — ClienteId repunta contra Empresas (ver CentroConfiguration).
        builder.HasOne<Empresa>().WithMany()
            .HasForeignKey(d => new { d.TenantId, d.ClienteId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Empresa>().WithMany()
            .HasForeignKey(d => new { d.TenantId, d.EmpresaId })
            .HasPrincipalKey(e => new { e.TenantId, e.Id })
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Vehiculo>().WithMany()
            .HasForeignKey(d => new { d.TenantId, d.VehiculoId })
            .HasPrincipalKey(v => new { v.TenantId, v.Id })
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Proyecto>().WithMany()
            .HasForeignKey(d => new { d.TenantId, d.ProyectoId })
            .HasPrincipalKey(p => new { p.TenantId, p.Id })
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<TipoDocumento>().WithMany()
            .HasForeignKey(d => new { d.TenantId, d.TipoDocumentoId })
            .HasPrincipalKey(t => new { t.TenantId, t.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // Sustitución: el documento que ocupa el lugar de este. FK compuesta con el Tenant sobre la propia tabla
        // (mismo patrón que las demás): un documento no puede apuntar a un sustituto de otro Tenant propietario
        // ni a un Id que no existe, y Restrict impide borrar el sustituto dejando al sustituido huérfano. Con
        // SustituidoPorDocumentoId nulo (MATCH SIMPLE) la FK no se comprueba.
        builder.HasOne<Documento>().WithMany()
            .HasForeignKey(d => new { d.TenantId, d.SustituidoPorDocumentoId })
            .HasPrincipalKey(d => new { d.TenantId, d.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // Prerequisito de la FK que AcreditacionDocumentoPlataforma declara hacia Documento.
        builder.HasIndex(d => new { d.TenantId, d.Id }).IsUnique();

        // Filtro global (soft delete + tenant) centralizado en CaeManagerDbContext.OnModelCreating.
    }
}
