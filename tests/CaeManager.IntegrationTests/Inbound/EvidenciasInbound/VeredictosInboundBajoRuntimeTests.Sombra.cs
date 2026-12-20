using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.EvidenciasInbound;

public partial class VeredictosInboundBajoRuntimeTests
{
    private static ObservacionSombraInbound Observacion(VeredictoInbound.Objeto original,
        bool oculta = true, bool abstenerse = false) =>
        ObservacionSombraInbound.Crear(original, new MetodoValidacionInbound("reglas-1"),
            abstenerse ? PropuestaValidacionInbound.Abstenerse : PropuestaValidacionInbound.Validar,
            abstenerse ? MotivoCotejoSombra.SinLectura : MotivoCotejoSombra.Coincidencia, oculta);

    [Fact]
    public async Task Sombra_solo_permite_lectura_para_exportar_y_fuerza_RLS()
    {
        await using var contexto = Contexto(_tce.Id);
        var acceso = await contexto.Database.SqlQueryRaw<bool>("""
            SELECT c.relrowsecurity AND c.relforcerowsecurity
                AND has_table_privilege('cae_app_runtime', c.oid, 'SELECT')
                AND NOT has_table_privilege('cae_app_runtime', c.oid, 'INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                AND NOT has_any_column_privilege('cae_app_runtime', c.oid, 'INSERT,UPDATE,REFERENCES')
                AND NOT EXISTS (
                SELECT 1 FROM unnest(ARRAY['cae_app_soporte','cae_app_aprovisionamiento']) rol
                 WHERE has_table_privilege(rol, c.oid, 'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                    OR has_any_column_privilege(rol, c.oid, 'SELECT,INSERT,UPDATE,REFERENCES')
            ) AS "Value" FROM pg_class c WHERE c.oid = 'public."ObservacionesSombraInbound"'::regclass
            """).SingleAsync();
        acceso.Should().BeTrue();

        var fila = Observacion(Objeto());
        contexto.ObservacionesSombraInbound.Add(fila);
        await contexto.SaveChangesAsync();

        // Consulta directa para probar la política de PostgreSQL sin el filtro de EF.
        await using var propio = Contexto(_tce.Id, _gestora);
        await using var ajeno = Contexto(_otro.Id, _usuarioOtroTenant);
        const string consulta = """SELECT "Id" AS "Value" FROM public."ObservacionesSombraInbound" """;
        (await propio.Database.SqlQueryRaw<Guid>(consulta).ToListAsync()).Should().BeEmpty();
        (await ajeno.Database.SqlQueryRaw<Guid>(consulta).ToListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Sombra_conserva_la_exposicion_y_la_contradiccion_pero_no_duplica_el_reintento_con_nulos()
    {
        var original = Objeto() with { FechaVencimiento = null };
        await using var contexto = Contexto(_tce.Id);
        contexto.ObservacionesSombraInbound.AddRange(Observacion(original), Observacion(original, oculta: false),
            Observacion(original, abstenerse: true));
        await contexto.SaveChangesAsync();
        var leidas = await contexto.ObservacionesSombraInbound.AsNoTracking().ToListAsync();
        var propuestas = leidas.Select(ObservacionValidacionInbound.Desde).ToArray();
        propuestas.Should().HaveCount(3).And.OnlyContain(o => o.Original == original && o.TenantTceId == _tce.Id
            && o.PropuestaEnUtc.Kind == DateTimeKind.Utc && o.PropuestaEnUtc != default);
        MedicionSombraInbound.Calcular(_tce.Id, propuestas, []).Single(r => r.OcultaAlGestorCae)
            .NoComparables.Should().Be(1);

        contexto.ObservacionesSombraInbound.Add(Observacion(original));
        var reintentar = () => contexto.SaveChangesAsync();
        var fallo = (await reintentar.Should().ThrowAsync<DbUpdateException>()).Which;
        ErrorDePostgres(fallo).ConstraintName.Should().Be("UX_ObservacionesSombra_Variante");
    }

    [Fact]
    public async Task Sombra_no_admite_contrato_o_tipo_de_otro_Tenant_ni_un_metodo_sin_prompt()
    {
        var original = Objeto();
        var sinPrompt = () => ObservacionSombraInbound.Crear(original, new("v1", "modelo"),
            PropuestaValidacionInbound.Validar, MotivoCotejoSombra.PropuestaModelo, true);
        sinPrompt.Should().Throw<ArgumentException>();
        await using var ajeno = Contexto(_otro.Id);
        ajeno.ObservacionesSombraInbound.Add(Observacion(original with { TenantOrigenId = _tce.Id }));
        var insertar = () => ajeno.SaveChangesAsync();
        var fallo = (await insertar.Should().ThrowAsync<DbUpdateException>()).Which;
        ErrorDePostgres(fallo).SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
    }

    [Fact]
    public async Task El_indice_anterior_solo_se_recupera_si_no_se_perderian_motivos_de_abstencion()
    {
        await using var contexto = Contexto(_tce.Id);
        var comandos = contexto.GetService<IMigrationsSqlGenerator>()
            .Generate(new ConservaMotivosSombraInbound().DownOperations, contexto.Model);
        comandos.Should().OnlyContain(c => !c.TransactionSuppressed);
        async Task<string?> Revertir()
        {
            await using var tx = await contexto.Database.BeginTransactionAsync();
            try
            {
                foreach (var comando in comandos)
                    await contexto.Database.ExecuteSqlRawAsync(comando.CommandText);
                return null;
            }
            catch (PostgresException ex)
            {
                return ex.SqlState;
            }
            finally
            {
                await tx.RollbackAsync();
            }
        }

        var original = Objeto();
        contexto.ObservacionesSombraInbound.Add(Observacion(original, abstenerse: true));
        await contexto.SaveChangesAsync();
        (await Revertir()).Should().BeNull();
        contexto.ObservacionesSombraInbound.Add(ObservacionSombraInbound.Crear(original, new MetodoValidacionInbound("reglas-1"),
            PropuestaValidacionInbound.Abstenerse, MotivoCotejoSombra.FirmaInsuficiente, true));
        await contexto.SaveChangesAsync();
        (await Revertir()).Should().Be("23505");
        (await contexto.ObservacionesSombraInbound.AsNoTracking().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Sombra_solo_revierte_sin_filas_y_con_instantanea_posterior_al_bloqueo()
    {
        await using var contexto = Contexto(_tce.Id);
        var comandos = contexto.GetService<IMigrationsSqlGenerator>()
            .Generate(new ReservaObservacionesSombraInbound().DownOperations, contexto.Model);
        comandos.Should().OnlyContain(c => !c.TransactionSuppressed);
        async Task<string?> Revertir(System.Data.IsolationLevel aislamiento)
        {
            await using var transaccion = await contexto.Database.BeginTransactionAsync(aislamiento);
            try
            {
                foreach (var comando in comandos)
                    await contexto.Database.ExecuteSqlRawAsync(comando.CommandText);
                (await contexto.Database.SqlQueryRaw<bool>("""
                    SELECT to_regclass('public."ObservacionesSombraInbound"') IS NULL AS "Value"
                    """).SingleAsync()).Should().BeTrue();
                return null;
            }
            catch (PostgresException ex)
            {
                return ex.SqlState;
            }
            finally
            {
                await transaccion.RollbackAsync();
            }
        }

        (await Revertir(System.Data.IsolationLevel.RepeatableRead)).Should().Be("25000");
        (await Revertir(System.Data.IsolationLevel.ReadCommitted)).Should().BeNull();
        contexto.ObservacionesSombraInbound.Add(Observacion(Objeto()));
        await contexto.SaveChangesAsync();
        (await Revertir(System.Data.IsolationLevel.ReadCommitted)).Should().Be("P0001");
        (await contexto.ObservacionesSombraInbound.CountAsync()).Should().Be(1);
    }
}
