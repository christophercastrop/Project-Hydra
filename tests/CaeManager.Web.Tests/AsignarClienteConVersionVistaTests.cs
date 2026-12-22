using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.AsignarClienteConversacion;
using CaeManager.Application.Comunicaciones.Matching;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Documentos;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;

namespace CaeManager.Web.Tests;

/// <summary>
/// Asignar el Cliente empresarial enseña el hilo entero a otra Asignación de Cartera: vale solo para los mensajes que se vieron.
/// El circuito no tiene rastreada la conversación, porque el detalle es una proyección: sin la versión vista, la carga del
/// Command lee la de ahora y no hay copia antigua con la que chocar.
/// </summary>
public class AsignarClienteConVersionVistaTests : HiloReasignadoEnOtroCircuito
{
    private IAlcanceDatosService SinTriaje => Doble.De<IAlcanceDatosService>((IReadOnlyList<Guid>)new[] { _clienteEmpresarialEnCartera }, false);

    [Fact]
    public async Task Un_mensaje_que_entra_despues_de_leer_el_detalle_rechaza_la_asignacion()
    {
        var id = await SembrarSinClienteEmpresarialAsync();
        await using var circuito = CrearContexto(_tenant);
        var visto = await LeerDetalleAsync(circuito, id);
        await RecibirMensajeAsync(id);

        var resultado = await AsignarAsync(circuito, id, visto.Version);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await GuardadaAsync(id)).ClienteId.Should().BeNull();

        // Tras volver a leer, la decisión ya incluye el mensaje y prospera en el mismo circuito.
        var releido = await LeerDetalleAsync(circuito, id);
        releido.Mensajes.Should().HaveCount(2);
        (await AsignarAsync(circuito, id, releido.Version)).EsExitoso.Should().BeTrue();
        (await GuardadaAsync(id)).ClienteId.Should().Be(_clienteEmpresarialEnCartera);
    }

    [Fact]
    public async Task Sin_cambios_desde_que_se_leyo_el_detalle_la_asignacion_prospera()
    {
        var id = await SembrarSinClienteEmpresarialAsync();
        await using var circuito = CrearContexto(_tenant);
        var visto = await LeerDetalleAsync(circuito, id);

        (await AsignarAsync(circuito, id, visto.Version)).EsExitoso.Should().BeTrue();

        (await GuardadaAsync(id)).ClienteId.Should().Be(_clienteEmpresarialEnCartera);
    }

    /// <summary>La versión se lee antes que los mensajes: el que entra entre las dos lecturas provoca el rechazo en vez de ocultarlo.</summary>
    [Fact]
    public async Task Un_mensaje_que_entra_mientras_se_lee_el_detalle_deja_la_version_anterior_y_la_asignacion_se_rechaza()
    {
        var id = await SembrarSinClienteEmpresarialAsync();
        var antes = (await GuardadaAsync(id)).Version;
        var llegada = new AntesDeLeerLosMensajes(() => RecibirMensajeAsync(id));
        await using var circuito = CrearContexto(new TenantActualAmbiental { TenantId = _tenant }, [llegada], []);

        var visto = await LeerDetalleAsync(circuito, id);

        llegada.Saltado.Should().BeTrue("el mensaje tiene que haber entrado entre las dos lecturas");
        visto.Mensajes.Should().HaveCount(2);
        visto.Version.Should().Be(antes);
        (await GuardadaAsync(id)).Version.Should().NotBe(antes);
        (await AsignarAsync(circuito, id, visto.Version)).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await GuardadaAsync(id)).ClienteId.Should().BeNull();
    }

    /// <summary>La versión no es autoridad: quien no alcanza la conversación no la asigna aunque acierte con la versión guardada.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_la_version_guardada_pero_fuera_de_la_cartera_responde_como_si_no_existiera(bool conOtroCliente)
    {
        var otro = conOtroCliente ? Guid.NewGuid() : (Guid?)null;
        var id = await SembrarAsync(otro);
        await using var circuito = CrearContexto(_tenant);

        var resultado = await AsignarAsync(circuito, id, (await GuardadaAsync(id)).Version, SinTriaje);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.NoEncontrada");
        (await GuardadaAsync(id)).ClienteId.Should().Be(otro);
    }

    private Task<Domain.Common.Result> AsignarAsync(CaeManagerDbContext circuito, Guid id, Guid version, IAlcanceDatosService? alcance = null) =>
        EscriturasTrasReasignarElHiloEnOtroCircuitoTests.EnviarAsync(
            new AsignarClienteConversacionCommand(id, _clienteEmpresarialEnCartera, version), circuito, alcance ?? Cartera);

    private Task<Guid> SembrarSinClienteEmpresarialAsync() => SembrarAsync(null);

    private async Task<Guid> SembrarAsync(Guid? clienteEmpresarialId)
    {
        await using var siembra = CrearContexto(_tenant);
        var conversacion = new Conversacion("Sin identificar", clienteEmpresarialId);
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "contacto@ejemplo.es", "Primero");
        siembra.Add(conversacion);
        await siembra.SaveChangesAsync();
        return conversacion.Id;
    }

    /// <summary>Otra vía (la ingesta) guarda un correo posterior en el mismo hilo.</summary>
    private async Task RecibirMensajeAsync(Guid id)
    {
        await using var ingesta = CrearContexto(_tenant);
        (await ingesta.Conversaciones.SingleAsync(c => c.Id == id)).AgregarMensaje(
            DireccionMensaje.Entrante, CanalConversacion.Correo, "contacto@otro.ejemplo.es", "Segundo", DateTime.UtcNow.AddMinutes(1));
        await ingesta.SaveChangesAsync();
    }

    private async Task<Conversacion> GuardadaAsync(Guid id)
    {
        await using var contexto = CrearContexto(_tenant);
        return await contexto.Conversaciones.AsNoTracking().SingleAsync(c => c.Id == id);
    }

    private async Task<ConversacionDetalleDto> LeerDetalleAsync(CaeManagerDbContext circuito, Guid id)
    {
        // Las tablas que lee el detalle y no crea la base, que son solo las de los Commands.
        await using (var contexto = CrearContexto(_tenant))
        {
            var guion = contexto.Database.GenerateCreateScript();
            foreach (var tabla in new[] { "SugerenciasVisitaCorreo", "TiposDocumento", "ClasificacionesRelevanciaCae" })
            {
                var inicio = guion.IndexOf($"CREATE TABLE \"{tabla}\"", StringComparison.Ordinal);
                inicio.Should().BeGreaterThanOrEqualTo(0, $"el guion generado debe incluir la tabla {tabla}");
                await using var orden = contexto.Database.GetDbConnection().CreateCommand();
                orden.CommandText = guion[inicio..(guion.IndexOf("\n);", inicio, StringComparison.Ordinal) + 3)]
                    .Replace("CREATE TABLE", "CREATE TABLE IF NOT EXISTS");
                await orden.ExecuteNonQueryAsync();
            }
        }

        var detalle = await new ObtenerConversacionPorIdQueryHandler(
                circuito, circuito, circuito, circuito, circuito,
                Doble.De<ILectorDocumentosLegibles>((IReadOnlyList<ResumenDocumentoLegible>)[]), circuito, circuito,
                Cartera, new SinSanear(), Doble.De<IMotorCoincidenciaConversacionesService>(), Doble.De<IPoliticaNotaInterna>())
            .Handle(new ObtenerConversacionPorIdQuery(id), CancellationToken.None);
        detalle.Should().NotBeNull();
        return detalle!;
    }

    private sealed class SinSanear : ISanitizadorHtmlService
    {
        public string Sanear(string? html) => html ?? string.Empty;
    }

    /// <summary>Ejecuta algo una vez, justo antes de la consulta de los mensajes del hilo.</summary>
    private sealed class AntesDeLeerLosMensajes(Func<Task> hacer) : DbCommandInterceptor
    {
        public bool Saltado { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Saltado && command.CommandText.Contains("FROM \"Mensajes\"", StringComparison.Ordinal))
            {
                Saltado = true;
                await hacer();
            }

            return result;
        }
    }
}