using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class EvidenciasInboundBajoRuntimeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_corte_de_la_edicion_serializa_el_alta_concurrente_sin_usar_la_fecha_de_inicio(bool altaPrimero)
    {
        var plantilla = PlantillaRequisitos.ParaCentro(_contrato.CentroId);
        var atributos = new AtributosRequisito(OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija,
            12, null, true, "Anterior", DestinatarioRequisito.Todos, TiposContratacion.Autonomo,
            ["Acreditación equivalente"], AmbitoDocumentoRequisito.GeneralTec);
        await using (var inicial = Contexto(_lector.Id, _usuarioLector))
        {
            await PedidosDelCentroDePrueba.RetirarAsync(inicial, _contrato.CentroId);
            var tipo = await inicial.TiposDocumento.SingleAsync(t => t.Id == _tipoFormacionX);
            plantilla.AnadirRequisito(tipo, null, atributos);
            inicial.PlantillasRequisitos.Add(plantilla);
            await inicial.SaveChangesAsync();
        }

        await using var alta = Contexto(_lector.Id, _usuarioLector);
        var nuevo = ContratoAcceso.Crear(_cliente, _contrato.CentroId, _contrato.EmpresaContratistaId,
            _hoy.AddDays(-70), null, null);
        alta.ContratosAcceso.Add(nuevo);
        await using var edicion = Contexto(_lector.Id, _usuarioLector);
        var editable = await edicion.PlantillasRequisitos.Include(p => p.Requisitos).SingleAsync(p => p.Id == plantilla.Id);
        var requisito = editable.Requisitos.Single();
        var formacion = await edicion.TiposDocumento.SingleAsync(t => t.Id == _tipoFormacionX);
        editable.EditarRequisitoParaAltasPosteriores(requisito.Id, formacion, null, atributos with { VigenciaMeses = 3, Criterio = "Nuevo" });

        var primero = altaPrimero ? alta : edicion;
        var segundo = altaPrimero ? edicion : alta;
        await using var transaccion = await primero.Database.BeginTransactionAsync();
        await primero.SaveChangesAsync();
        var pendiente = segundo.SaveChangesAsync();
        bool espero;
        try
        {
            espero = await EsperaAlBloqueanteAsync(Pid(primero), pendiente);
        }
        finally
        {
            await transaccion.CommitAsync();
            await pendiente;
        }
        espero.Should().BeTrue("el alta y el cambio de criterio comparten el bloqueo de su Tenant TCE");

        await using var consulta = Contexto(_lector.Id, _usuarioLector);
        var actual = (await consulta.PlantillasRequisitos.Include(p => p.Requisitos)
            .SingleAsync(p => p.Id == plantilla.Id)).Requisitos.Single();
        var anteriores = actual.HistorialEdiciones;
        var revision = anteriores.Revisiones.Should().ContainSingle().Which;
        nuevo.OrdenAltaRequisitos.Should().BeGreaterThan(_contrato.OrdenAltaRequisitos);
        revision.HastaAltaInclusive.Should().Be(altaPrimero ? nuevo.OrdenAltaRequisitos : _contrato.OrdenAltaRequisitos);
        anteriores.ParaContrato(actual, _contrato.OrdenAltaRequisitos).Equivalencias.Should().Equal("Acreditación equivalente");
        anteriores.ParaContrato(actual, _contrato.OrdenAltaRequisitos).Criterio.Should().Be("Anterior");
        anteriores.ParaContrato(actual, nuevo.OrdenAltaRequisitos).VigenciaMeses.Should().Be(altaPrimero ? 12 : 3);
        actual.Criterio.Should().Be("Nuevo");

        await using (var conexion = new NpgsqlConnection(_cadena))
        {
            await conexion.OpenAsync();
            await using var reversion = await conexion.BeginTransactionAsync();
            var sql = new OrdenAltaYRevisionesRequisitoInbound().DownOperations.OfType<SqlOperation>().Single().Sql;
            await using var revertir = new NpgsqlCommand(sql, conexion, reversion);
            var error = await FluentActions.Awaiting(() => revertir.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
            error.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
            await reversion.RollbackAsync();
        }

        var fallo = await FluentActions.Awaiting(() => consulta.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE public.\"RequisitosPlantilla\" SET \"HistorialEdiciones\" = '[]'::jsonb WHERE \"Id\" = {actual.Id}"))
            .Should().ThrowAsync<PostgresException>();
        fallo.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_corte_de_la_edicion_exige_cambio_real_y_guardado_de_la_plantilla(bool cambiaAtributos)
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        await PedidosDelCentroDePrueba.RetirarAsync(contexto, _contrato.CentroId);
        var tipo = await contexto.TiposDocumento.SingleAsync(t => t.Id == _tipoFormacionX);
        var plantilla = PlantillaRequisitos.ParaCentro(_contrato.CentroId);
        var requisito = plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(
            OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, null, true, null,
            DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        contexto.PlantillasRequisitos.Add(plantilla);
        await contexto.SaveChangesAsync();

        await using var transaccion = await contexto.Database.BeginTransactionAsync();
        await contexto.Database.ExecuteSqlRawAsync("SET CONSTRAINTS ALL IMMEDIATE");
        var meses = cambiaAtributos ? 3 : 12;
        var fallo = await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE public.\"RequisitosPlantilla\" SET \"VersionSoloAltasPosteriores\" = {plantilla.Version}, \"VigenciaMeses\" = {meses} WHERE \"Id\" = {requisito.Id}"))
            .Should().ThrowAsync<PostgresException>();
        fallo.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
    }

    [Fact]
    public async Task El_corte_de_la_edicion_general_no_se_activa_sin_permiso_de_revalidar()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        await PedidosDelCentroDePrueba.RetirarAsync(contexto, _contrato.CentroId);
        var tipo = await contexto.TiposDocumento.SingleAsync(t => t.Id == _tipoFormacionX);
        var plantilla = PlantillaRequisitos.ParaCentro(_contrato.CentroId);
        var atributos = new AtributosRequisito(OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, null,
            true, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);
        var requisito = plantilla.AnadirRequisito(tipo, null, atributos);
        contexto.PlantillasRequisitos.Add(plantilla);
        await contexto.SaveChangesAsync();
        plantilla.EditarRequisitoTambienParaExistentes(requisito.Id, tipo, null, atributos with { VigenciaMeses = 3 });
        var error = await FluentActions.Awaiting(() => contexto.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
        error.Which.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        contexto.ChangeTracker.Clear();
        var actual = await contexto.Set<RequisitoPlantilla>().SingleAsync(r => r.Id == requisito.Id);
        actual.VersionTambienExistentes.Should().BeNull();
        actual.VigenciaMeses.Should().Be(12);
        actual.HistorialEdiciones.Revisiones.Should().BeEmpty();
    }

    [Fact]
    public async Task El_corte_de_la_edicion_reserva_el_historial_aunque_Soporte_Talveg_lea_la_regla_actual()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var consulta = new NpgsqlCommand("""
            SELECT has_column_privilege('cae_app_soporte', 'public."RequisitosPlantilla"', 'Criterio', 'SELECT')
               AND NOT has_column_privilege('cae_app_soporte', 'public."RequisitosPlantilla"', 'HistorialEdiciones', 'SELECT')
               AND NOT has_column_privilege('cae_app_soporte', 'public."RequisitosPlantilla"', 'VersionSoloAltasPosteriores', 'SELECT')
               AND NOT has_column_privilege('cae_app_soporte', 'public."RequisitosPlantilla"', 'VersionTambienExistentes', 'SELECT')
            """, conexion);
        (await consulta.ExecuteScalarAsync()).Should().Be(true);
    }
}
