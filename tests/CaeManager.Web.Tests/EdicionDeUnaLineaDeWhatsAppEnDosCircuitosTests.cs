using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Integraciones.Commands.ActualizarLineaWhatsApp;
using CaeManager.Domain.Common;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;

namespace CaeManager.Web.Tests;

/// <summary>
/// Dos personas con la misma línea de WhatsApp abierta, cada una en su circuito y con el rastreo real de EF: la que guarda con
/// una versión antigua recibe el conflicto y no pisa nada, y quien trae la vigente guarda aunque su circuito tuviera cargada
/// la línea de antes.
/// </summary>
public class EdicionDeUnaLineaDeWhatsAppEnDosCircuitosTests : HiloReasignadoEnOtroCircuito
{
    private readonly Guid _primero = Guid.NewGuid();
    private readonly Guid _segundo = Guid.NewGuid();
    private readonly Guid _tercero = Guid.NewGuid();

    [Fact]
    public async Task La_segunda_edicion_con_la_version_de_partida_recibe_el_conflicto_y_no_pisa_la_primera()
    {
        var lineaId = await SembrarLineaAsync(_primero);
        var versionDePartida = await LeerVersionAsync(lineaId);
        await using var circuitoA = CrearContexto(_tenant);
        await using var circuitoB = CrearContexto(_tenant);

        (await EditarAsync(circuitoA, lineaId, versionDePartida, _primero, _segundo)).EsExitoso.Should().BeTrue();
        var segunda = await EditarAsync(circuitoB, lineaId, versionDePartida, _tercero);

        segunda.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await LeerMiembrosAsync(lineaId)).Should().BeEquivalentTo([_primero, _segundo]);
    }

    /// <summary>
    /// La otra persona guarda entre la comparación y la escritura: lo detecta la base, no la comparación. Cada una añade a
    /// alguien distinto y ninguna toca una fila de la otra, así que solo pueden chocar por la versión de la conexión.
    /// </summary>
    [Fact]
    public async Task Dos_ediciones_a_la_vez_no_se_guardan_las_dos()
    {
        var lineaId = await SembrarLineaAsync(_primero);
        var versionDePartida = await LeerVersionAsync(lineaId);
        var seCruzo = false;
        await using var circuito = CrearContexto(new TenantActualAmbiental { TenantId = _tenant }, [new AlGuardar(async () =>
        {
            if (seCruzo) return;
            seCruzo = true;
            await using var otro = CrearContexto(_tenant);
            (await EditarAsync(otro, lineaId, versionDePartida, _primero, _segundo)).EsExitoso.Should().BeTrue();
        })], []);

        await FluentActions.Awaiting(() => EditarAsync(circuito, lineaId, versionDePartida, _primero, _tercero))
            .Should().ThrowAsync<DbUpdateConcurrencyException>("ConcurrenciaBehavior la traduce al mismo aviso");

        seCruzo.Should().BeTrue("control del instrumento");
        (await LeerMiembrosAsync(lineaId)).Should().BeEquivalentTo([_primero, _segundo]);
    }

    [Fact]
    public async Task La_misma_persona_guarda_dos_veces_seguidas_con_la_version_releida()
    {
        var lineaId = await SembrarLineaAsync(_primero);
        await using var circuito = CrearContexto(_tenant);

        (await EditarAsync(circuito, lineaId, await LeerVersionAsync(lineaId), _primero, _segundo)).EsExitoso.Should().BeTrue();
        (await EditarAsync(circuito, lineaId, await LeerVersionAsync(lineaId), _segundo, _tercero)).EsExitoso.Should().BeTrue();

        (await LeerMiembrosAsync(lineaId)).Should().BeEquivalentTo([_segundo, _tercero]);
    }

    [Fact]
    public async Task Tras_el_cambio_de_otra_persona_se_guarda_con_la_version_releida_aunque_el_circuito_tuviera_la_linea_de_antes()
    {
        var lineaId = await SembrarLineaAsync(_primero);
        await using var circuito = CrearContexto(_tenant);
        await using var otro = CrearContexto(_tenant);
        (await EditarAsync(circuito, lineaId, await LeerVersionAsync(lineaId), _primero, _segundo)).EsExitoso.Should().BeTrue();
        // La otra persona quita a uno de los que este circuito tiene cargados.
        (await EditarAsync(otro, lineaId, await LeerVersionAsync(lineaId), _primero)).EsExitoso.Should().BeTrue();

        var resultado = await EditarAsync(circuito, lineaId, await LeerVersionAsync(lineaId), _tercero);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : null);
        (await LeerMiembrosAsync(lineaId)).Should().BeEquivalentTo([_tercero]);
    }

    [Fact]
    public async Task La_edicion_lee_el_grupo_en_una_consulta_y_recoge_las_altas_y_bajas_del_otro_circuito()
    {
        var lineaId = await SembrarLineaAsync(_primero, _segundo);
        var contador = new LecturasDelGrupo();
        await using var circuito = CrearContexto(new TenantActualAmbiental { TenantId = _tenant }, [contador], []);
        var lineas = new LineaWhatsAppRepository(circuito);
        var inicial = await lineas.ObtenerActualPorIdAsync(lineaId);
        circuito.Entry(inicial!).Collection(l => l.MiembrosPool).IsLoaded.Should().BeTrue();
        inicial!.MiembrosPool.Select(m => m.UsuarioId).Should().BeEquivalentTo([_primero, _segundo]);
        contador.Lecturas.Should().Be(1);

        await using var otro = CrearContexto(_tenant);
        (await EditarAsync(otro, lineaId, await LeerVersionAsync(lineaId), _segundo, _tercero)).EsExitoso.Should().BeTrue();

        var actual = await lineas.ObtenerActualPorIdAsync(lineaId);

        actual!.MiembrosPool.Select(m => m.UsuarioId).Should().BeEquivalentTo([_segundo, _tercero]);
        circuito.MiembrosPoolLinea.Local.Select(m => m.UsuarioId).Should().BeEquivalentTo([_segundo, _tercero]);
        contador.Lecturas.Should().Be(2);
    }

    private sealed class LecturasDelGrupo : DbCommandInterceptor
    {
        public int Lecturas { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains(nameof(CaeManagerDbContext.MiembrosPoolLinea), StringComparison.Ordinal))
                Lecturas++;

            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task Con_la_version_vigente_se_puede_restablecer_el_mensaje_automatico_tras_la_edicion_de_otro_circuito()
    {
        const string inicial = "¿De qué empresa nos escribes?";
        const string alternativo = "¿En qué podemos ayudarte?";
        var lineaId = await SembrarLineaAsync(_primero);
        await using var circuito = CrearContexto(_tenant);
        await using var otro = CrearContexto(_tenant);

        async Task GuardarAsync(CaeManagerDbContext contexto, string mensaje)
        {
            var version = await LeerVersionAsync(lineaId);
            var resultado = await EditarConMensajeAsync(contexto, lineaId, version, mensaje, _primero);
            resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : null);

            await using var lectura = CrearContexto(_tenant);
            var guardado = await lectura.LineasWhatsApp.Where(l => l.Id == lineaId).Select(l => l.MensajeAutoTriage).SingleAsync();
            guardado.Should().Be(mensaje);
        }

        await GuardarAsync(circuito, inicial);
        await GuardarAsync(otro, alternativo);
        circuito.LineasWhatsApp.Local.Single(l => l.Id == lineaId).MensajeAutoTriage.Should().Be(inicial);
        await GuardarAsync(circuito, inicial);
    }

    private static Task<Result> EditarAsync(CaeManagerDbContext circuito, Guid lineaId, Guid version, params Guid[] grupo) =>
        EditarConMensajeAsync(circuito, lineaId, version, null, grupo);

    private static Task<Result> EditarConMensajeAsync(
        CaeManagerDbContext circuito, Guid lineaId, Guid version, string? mensaje, params Guid[] grupo) =>
        new ActualizarLineaWhatsAppCommandHandler(
                new LineaWhatsAppRepository(circuito), new ConexionIntegracionRepository(circuito),
                Doble.De<IDirectorioUsuariosService>(), Doble.De<ICurrentUserService>("Administrador"), circuito)
            .Handle(new ActualizarLineaWhatsAppCommand(lineaId, version, null, ModoAsignacionLinea.PoolInbound, null, grupo, mensaje),
                CancellationToken.None);

    private async Task<Guid> SembrarLineaAsync(params Guid[] grupo)
    {
        await using var siembra = CrearContexto(_tenant);
        var conexion = new ConexionIntegracion("+34600000001", "Línea", proveedor: ProveedorIntegracion.WhatsApp);
        var linea = new LineaWhatsApp(conexion.Id, "111222333", "waba-1", "+34600000001", "token", ModoAsignacionLinea.PoolInbound);
        linea.ReemplazarMiembrosPool(grupo);
        siembra.AddRange(conexion, linea);
        await siembra.SaveChangesAsync();
        return linea.Id;
    }

    /// <summary>La versión que daría a la pantalla una carga hecha ahora.</summary>
    private async Task<Guid> LeerVersionAsync(Guid lineaId)
    {
        await using var lectura = CrearContexto(_tenant);
        return await lectura.LineasWhatsApp.Where(l => l.Id == lineaId)
            .Join(lectura.ConexionesIntegracion, l => l.ConexionIntegracionId, c => c.Id, (_, c) => c.Version).SingleAsync();
    }

    private async Task<List<Guid>> LeerMiembrosAsync(Guid lineaId)
    {
        await using var lectura = CrearContexto(_tenant);
        return (await lectura.LineasWhatsApp.AsNoTracking().Include(l => l.MiembrosPool).SingleAsync(l => l.Id == lineaId))
            .MiembrosPool.Select(m => m.UsuarioId).ToList();
    }
}
