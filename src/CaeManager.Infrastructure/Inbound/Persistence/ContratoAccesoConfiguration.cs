using CaeManager.Domain.Centros;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Empresas;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class ContratoAccesoConfiguration : IEntityTypeConfiguration<ContratoAcceso>
{
    public void Configure(EntityTypeBuilder<ContratoAcceso> builder)
    {
        // Respaldo en la base de las invariantes de ContratoAcceso.Crear/Actualizar/Finalizar y del validador del alta:
        // una escritura que se salte el dominio (SQL, migración de datos) tampoco puede dejarlas rotas.
        builder.ToTable("ContratosAcceso", t =>
        {
            t.HasCheckConstraint(
                "CK_ContratosAcceso_ContratistaDistintaDelCliente",
                $"\"{nameof(ContratoAcceso.ClienteEmpresarialId)}\" <> \"{nameof(ContratoAcceso.EmpresaContratistaId)}\"");
            t.HasCheckConstraint("CK_ContratosAcceso_PeriodoEnGeneral",
                """
                ("InicioGeneralSiAcotado" IS NULL AND "FinGeneralSiAcotado" IS NULL)
                OR ("ContratoGeneralId" IS NOT NULL AND "InicioGeneralSiAcotado" IS NOT NULL
                    AND "FechaInicio" >= "InicioGeneralSiAcotado" AND "FechaFin" IS NOT NULL
                    AND ("FinGeneralSiAcotado" IS NULL OR "FechaFin" <= "FinGeneralSiAcotado"))
                """.ReplaceLineEndings("\n"));
            t.HasCheckConstraint(
                "CK_ContratosAcceso_FinNoAnteriorAlInicio",
                $"\"{nameof(ContratoAcceso.FechaFin)}\" IS NULL " +
                $"OR \"{nameof(ContratoAcceso.FechaFin)}\" >= \"{nameof(ContratoAcceso.FechaInicio)}\"");
            t.HasCheckConstraint(
                "CK_ContratosAcceso_CierreNoAnteriorAlInicio",
                $"\"{nameof(ContratoAcceso.FechaCierreReal)}\" IS NULL " +
                $"OR \"{nameof(ContratoAcceso.FechaCierreReal)}\" >= \"{nameof(ContratoAcceso.FechaInicio)}\"");
            // El Tenant de la Empresa contratista nunca es el propio: ContratoAcceso.VincularTenantContratista no lo ve
            // en un contrato aún sin guardar, y el comando lo compara con el Tenant activo.
            t.HasCheckConstraint(
                "CK_ContratosAcceso_TenantContratistaAjeno",
                $"\"{nameof(ContratoAcceso.TenantContratistaId)}\" IS NULL " +
                $"OR \"{nameof(ContratoAcceso.TenantContratistaId)}\" <> \"{nameof(ContratoAcceso.TenantId)}\"");
            // B-05: los límites de CondicionesContratoAcceso y el estado Finalizado con su cierre real.
            t.HasCheckConstraint(
                "CK_ContratosAcceso_NivelMaxSubcontrata",
                $"\"{nameof(ContratoAcceso.NivelMaxSubcontrata)}\" IS NULL " +
                $"OR \"{nameof(ContratoAcceso.NivelMaxSubcontrata)}\" BETWEEN 0 AND {CondicionesContratoAcceso.NivelSubcontrataMaximo}");
            t.HasCheckConstraint(
                "CK_ContratosAcceso_CuposNoNegativos",
                $"(\"{nameof(ContratoAcceso.CupoTrabajadores)}\" IS NULL OR \"{nameof(ContratoAcceso.CupoTrabajadores)}\" >= 0) " +
                $"AND (\"{nameof(ContratoAcceso.CupoSubcontratas)}\" IS NULL OR \"{nameof(ContratoAcceso.CupoSubcontratas)}\" >= 0)");
            t.HasCheckConstraint(
                "CK_ContratosAcceso_CupoSubcontratistaPositivo",
                $"\"{nameof(ContratoAcceso.CupoTrabajadoresSubcontratista)}\" IS NULL " +
                $"OR \"{nameof(ContratoAcceso.CupoTrabajadoresSubcontratista)}\" > 0");
            t.HasCheckConstraint(
                "CK_ContratosAcceso_NombreNoEnBlanco",
                $"\"{nameof(ContratoAcceso.Nombre)}\" IS NULL OR \"{nameof(ContratoAcceso.Nombre)}\" ~ '[^[:space:]]'");
            // El motivo, si lo hay, no está en blanco: el dominio recorta y trata uno en blanco como ausente.
            t.HasCheckConstraint(
                "CK_ContratosAcceso_MotivoSiHayCupo",
                $"(\"{nameof(ContratoAcceso.CupoTrabajadores)}\" IS NULL AND \"{nameof(ContratoAcceso.CupoSubcontratas)}\" IS NULL " +
                $"AND \"{nameof(ContratoAcceso.CupoTrabajadoresSubcontratista)}\" IS NULL) " +
                $"= (\"{nameof(ContratoAcceso.MotivoCupo)}\" IS NULL) " +
                $"AND (\"{nameof(ContratoAcceso.MotivoCupo)}\" IS NULL OR \"{nameof(ContratoAcceso.MotivoCupo)}\" ~ '[^[:space:]]')");
            // Un Finalizado tiene siempre su cierre real. El Reabrir de la ranura anterior durante el relevo azul/verde no
            // llega a este CHECK: lo rechaza antes, en cualquier estado, el disparador TR_ContratosAcceso_CierreIrreversible de
            // la migración AnadeEstadoContratoAcceso (D-21 retira Reabrir; EF no modela disparadores).
            t.HasCheckConstraint(
                "CK_ContratosAcceso_FinalizadoConCierre",
                $"\"{nameof(ContratoAcceso.Estado)}\" <> 'Finalizado' OR \"{nameof(ContratoAcceso.FechaCierreReal)}\" IS NOT NULL");
            // Los enums se guardan como texto: solo sus nombres (un NULL de Tipo o PropiaActividad pasa el CHECK).
            t.HasCheckConstraint("CK_ContratosAcceso_Estado", EnValoresDe<EstadoContratoAcceso>(nameof(ContratoAcceso.Estado)));
            t.HasCheckConstraint("CK_ContratosAcceso_Tipo", EnValoresDe<TipoContratoAcceso>(nameof(ContratoAcceso.Tipo)));
            t.HasCheckConstraint(
                "CK_ContratosAcceso_PropiaActividad", EnValoresDe<PropiaActividadContrato>(nameof(ContratoAcceso.PropiaActividad)));
            t.HasCheckConstraint("CK_ContratosAcceso_ActivoSinDuda",
                "\"Estado\" <> 'Activo' OR \"PropiaActividad\" IS DISTINCT FROM 'NoLoSe'");
            // ISO 3166-1 alfa-2 en mayúsculas, como lo normaliza ContratoAcceso.FijarPaisEmpresaContratista; nulo, desconocido.
            t.HasCheckConstraint(
                "CK_ContratosAcceso_PaisEmpresaContratista",
                $"\"{nameof(ContratoAcceso.PaisEmpresaContratista)}\" IS NULL OR \"{nameof(ContratoAcceso.PaisEmpresaContratista)}\" ~ '^[A-Z]{{2}}$'");
            // B-06: el contacto de la Empresa contratista va entero o no va (los contratos anteriores no lo tienen), y nunca en
            // blanco: el dominio recorta y exige los dos (ContratoAcceso.EstablecerContacto).
            t.HasCheckConstraint(
                "CK_ContratosAcceso_ContactoCompleto",
                $"(\"{nameof(ContratoAcceso.ContactoNombre)}\" IS NULL) = (\"{nameof(ContratoAcceso.ContactoCorreo)}\" IS NULL) " +
                $"AND (\"{nameof(ContratoAcceso.ContactoNombre)}\" IS NULL OR \"{nameof(ContratoAcceso.ContactoNombre)}\" ~ '[^[:space:]]') " +
                $"AND (\"{nameof(ContratoAcceso.ContactoCorreo)}\" IS NULL OR \"{nameof(ContratoAcceso.ContactoCorreo)}\" ~ '[^[:space:]]')");
        });
        builder.HasKey(c => c.Id);
        builder.Property(c => c.OrdenAltaRequisitos).HasDefaultValue(0L).ValueGeneratedOnAdd();
        builder.HasIndex(c => new { c.TenantId, c.OrdenAltaRequisitos }).IsUnique()
            .HasFilter("\"OrdenAltaRequisitos\" > 0");

        builder.Property(c => c.Notas).HasMaxLength(ContratoAcceso.LongitudMaximaNotas);
        builder.Property(c => c.Nombre).HasMaxLength(ContratoAcceso.LongitudMaximaNombre);

        // Texto, como el estado de EvidenciasInbound. Sin valor por defecto en el modelo, a propósito: EF manda siempre el
        // estado. El DEFAULT 'Activo' de la columna lo pone la migración solo para las altas de la ranura anterior, que no
        // conocen la columna y daban de alta contratos abiertos.
        builder.Property(c => c.Estado).HasConversion<string>().HasMaxLength(30);
        builder.Property(c => c.Tipo).HasConversion<string>().HasMaxLength(30);
        builder.Property(c => c.PropiaActividad).HasConversion<string>().HasMaxLength(30);
        builder.Property(c => c.MotivoCupo).HasMaxLength(CondicionesContratoAcceso.LongitudMaximaMotivoCupo);
        builder.Property(c => c.PaisEmpresaContratista).HasMaxLength(ContratoAcceso.LongitudPais);
        builder.Property(c => c.ContactoNombre).HasMaxLength(ContratoAcceso.LongitudMaximaContactoNombre);
        builder.Property(c => c.ContactoCorreo).HasMaxLength(ContratoAcceso.LongitudMaximaContactoCorreo);
        builder.Ignore(c => c.Condiciones);
        builder.Ignore(c => c.EsGeneral);

        // Cascade y no Restrict: la única vía que borra un contrato es la retirada de un Tenant de demostración
        // (RetiradaTenantDemoService), y la ranura anterior la ejecuta sin conocer el historial; con Restrict fallaría a
        // medias. Borrar el contrato padre no edita el historial: el runtime sigue sin UPDATE ni DELETE sobre la tabla.
        builder.HasMany(c => c.HistorialVigencia)
            .WithOne()
            .HasForeignKey(h => new { h.TenantId, h.ContratoAccesoId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(c => c.HistorialVigencia).UsePropertyAccessMode(PropertyAccessMode.Field);

        // IN-44: las Empresas contratistas del contrato. La FK lleva también ClienteEmpresarialId, contra la clave
        // alternativa (TenantId, Id, ClienteEmpresarialId), para que el CHECK de la participación pueda comparar la
        // contratista con el Cliente empresarial del contrato sin leer otra tabla. Cascade por la misma razón que el
        // historial: la retirada de un Tenant de demostración de la ranura anterior solo borra el contrato.
        builder.HasMany(c => c.Participaciones)
            .WithOne()
            .HasForeignKey(p => new { p.TenantId, p.ContratoAccesoId, p.ClienteEmpresarialId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id, c.ClienteEmpresarialId })
            .OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(c => c.Participaciones).UsePropertyAccessMode(PropertyAccessMode.Field);

        // Se conserva incluso tras la baja lógica. Cada grupo empieza en la posición cero.
        builder.Property(c => c.HuellaAlta).HasMaxLength(64);
        builder.HasIndex(c => new { c.TenantId, c.OperacionAltaId, c.PosicionAlta }).IsUnique()
            .HasDatabaseName("UX_ContratosAcceso_OperacionAlta")
            .HasFilter("\"OperacionAltaId\" IS NOT NULL");

        // Contrato general del Centro: una Empresa contratista está una sola vez en él mientras su fila siga abierta. Que no
        // haya dos generales solapados en un Centro lo impone EX_ContratosAcceso_GeneralUnicoPorCentro, que crea la migración
        // AnadeContratoGeneralYLimites (EF no modela restricciones de exclusión). ContratoGeneralId no es FK: agrupa filas y
        // la primera puede retirarse sin que acabe el contrato general.
        builder.HasIndex(c => new { c.TenantId, c.ContratoGeneralId, c.EmpresaContratistaId }).IsUnique()
            .HasDatabaseName("UX_ContratosAcceso_EmpresaEnGeneral")
            .HasFilter("\"ContratoGeneralId\" IS NOT NULL AND NOT \"EstaEliminado\" AND \"FechaCierreReal\" IS NULL " +
                "AND \"Estado\" IN ('PendienteDeConfirmar', 'Activo', 'Suspendido')");

        // Sin índice único por (Centro, Empresa contratista): los contratos solapados no se prohíben (D-20, DECISION_LOG
        // 2026-11-14). Estos dos índices sirven a las lecturas por Centro y por Empresa contratista.
        builder.HasIndex(c => new { c.TenantId, c.CentroId });
        builder.HasIndex(c => new { c.TenantId, c.EmpresaContratistaId });

        // El Cliente empresarial titular y la Empresa contratista son las dos Empresas del mismo Tenant propietario.
        builder.HasOne<Empresa>().WithMany()
            .HasForeignKey(c => new { c.TenantId, c.ClienteEmpresarialId })
            .HasPrincipalKey(e => new { e.TenantId, e.Id })
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Empresa>().WithMany()
            .HasForeignKey(c => new { c.TenantId, c.EmpresaContratistaId })
            .HasPrincipalKey(e => new { e.TenantId, e.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // Compuesta con ClienteEmpresarialId, como en ProyectoConfiguration: contra la clave alternativa de Centro
        // (TenantId, Id, ClienteId), un contrato cuyo ClienteEmpresarialId no case con el ClienteId del Centro es
        // irrepresentable en la base, no solo rechazado por CrearContratoAccesoCommand.
        builder.HasOne<Centro>().WithMany()
            .HasForeignKey(c => new { c.TenantId, c.CentroId, c.ClienteEmpresarialId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id, c.ClienteId })
            .OnDelete(DeleteBehavior.Restrict);

        // Las FK compuestas de las filas hijas del contrato (EvidenciasInbound) apuntan a (TenantId, Id): la clave alternativa
        // que EF crea por su HasPrincipalKey basta, sin un índice único que la repita.

        // Filtro global (soft delete + tenant) centralizado en CaeManagerDbContext.OnModelCreating.
    }

    /// <summary>
    /// CHECK con los nombres del enum, que es como se guarda (<c>HasConversion&lt;string&gt;</c>): un valor nuevo del enum
    /// cambia el modelo y obliga a una migración, en vez de fallar solo al insertar. El mismo criterio que
    /// <c>SolicitudAltaConfiguration.EnValoresDe</c>, sin cruzar la frontera entre persistencias de módulo.
    /// </summary>
    internal static string EnValoresDe<TEnum>(string columna) where TEnum : struct, Enum =>
        $"\"{columna}\" IN ({string.Join(", ", Enum.GetNames<TEnum>().Select(n => $"'{n}'"))})";
}
