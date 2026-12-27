using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Cumplimiento.AceptacionContractual;
using CaeManager.Application.Marco.Queries.ObtenerContextoMarco;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.Cumplimiento;
using CaeManager.Web.Services;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Infrastructure;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El mensaje con el que la página arranca su circuito lleva los descriptores de los componentes raíz y el estado que dejó el
/// prerenderizado, y el hub lo corta en <see cref="OpcionesCircuitosBlazor.TamanoMaximoMensajeRecibido"/>. Aquí se mide el
/// estado ya cifrado, tal como viaja, con la cartera que sea; el mensaje entero y en páginas reales lo mide
/// <c>ArranqueDelCircuitoE2ETests</c>.
/// </summary>
public class MensajeDeArranqueDelCircuitoTests
{
    /// <summary>
    /// Lo que ocupa el mensaje sin el estado: unos 20 KB de descriptores (25 componentes raíz, la página de Inbound con más,
    /// medido el 2026-12-27) y 1,5 KB de envoltorio, más 2 KB para que crezca.
    /// </summary>
    private const int ReservaDelRestoDelMensaje = 24 * 1024;

    private static readonly Guid Origen = Guid.Parse("eeeeeeee-0000-0000-0000-000000000001");
    private static readonly Guid Usuario = Guid.Parse("eeeeeeee-0000-0000-0000-0000000000aa");

    [Fact]
    public async Task El_estado_que_vuelve_al_servidor_cabe_en_el_mensaje_con_cualquier_numero_de_Empresas()
    {
        for (var empresas = 0; empresas <= ContextoMarcoDelAmbito.MaximoEmpresasPersistidas + 1; empresas++)
        {
            var (viaja, guardado) = await EstadoQueViajaAsync(empresas);

            (ReservaDelRestoDelMensaje + viaja).Should().BeLessThan(
                (int)OpcionesCircuitosBlazor.TamanoMaximoMensajeRecibido,
                "con {0} Empresas el servidor cerraría la conexión y la página no se pintaría", empresas);
            DelMarco(guardado).Sum(v => v.Value.Length).Should().BeLessThanOrEqualTo(ContextoMarcoDelAmbito.MaximoBytesPersistidos, "con {0} Empresas", empresas);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Una_cartera_corriente_viaja_entera_del_prerenderizado_al_circuito(int empresas)
    {
        var (_, guardado) = await EstadoQueViajaAsync(empresas);

        DelMarco(guardado).Should().HaveCount(2);
    }

    /// <summary>
    /// El tope se decide serializando con las opciones de serie y Blazor guarda con las suyas (nombres en camelCase): el tamaño
    /// tiene que ser el mismo, comprimido y todo.
    /// </summary>
    [Fact]
    public async Task Lo_que_guarda_el_framework_ocupa_lo_que_se_midio()
    {
        var (_, guardado) = await EstadoQueViajaAsync(empresas: 3);
        var marco = guardado[ContextoMarcoDelAmbito.ClavePersistencia];
        var porPapel = guardado[ContextoMarcoDelAmbito.ClavePersistenciaPorPapel];

        JsonSerializer.SerializeToUtf8Bytes(JsonSerializer.Deserialize<ContextoMarcoDelAmbito.ContextoPersistido>(marco, JsonSerializerOptions.Web))
            .Length.Should().Be(marco.Length);
        JsonSerializer.SerializeToUtf8Bytes(JsonSerializer.Deserialize<ContextoMarcoDelAmbito.ListaPorPapelPersistida>(porPapel, JsonSerializerOptions.Web))
            .Length.Should().Be(porPapel.Length);
    }

    private static IEnumerable<KeyValuePair<string, byte[]>> DelMarco(IReadOnlyDictionary<string, byte[]> guardado) =>
        guardado.Where(v => v.Key is ContextoMarcoDelAmbito.ClavePersistencia or ContextoMarcoDelAmbito.ClavePersistenciaPorPapel);

    /// <summary>
    /// El estado del marco, más el mayor que dejan los otros que persisten (los términos, los documentos contractuales con seis
    /// pendientes y el token antiforgery del framework), cifrado como lo hace el framework: cada valor en base64 dentro de un
    /// JSON, Data Protection y otra vez base64.
    /// </summary>
    private static async Task<(int Caracteres, IReadOnlyDictionary<string, byte[]> Guardado)> EstadoQueViajaAsync(int empresas)
    {
        var gestor = new ComponentStatePersistenceManager(NullLogger<ComponentStatePersistenceManager>.Instance);
        await gestor.RestoreStateAsync(new Almacen());
        var servicios = new ServiceCollection();
        servicios.AddSingleton<IMediator>(new Mediador(empresas));
        servicios.AddSingleton<ICurrentUserService>(new UsuarioActual());
        servicios.AddSingleton<ITenantActual>(new TenantActual());
        servicios.AddSingleton<IClienteActivoSeleccionado>(new Seleccion());
        servicios.AddSingleton(gestor.State);
        servicios.AddScoped<ContextoMarcoDelAmbito>();
        await using var proveedor = servicios.BuildServiceProvider();
        await using var ambito = proveedor.CreateAsyncScope();
        var marco = ambito.ServiceProvider.GetRequiredService<ContextoMarcoDelAmbito>();
        await marco.ObtenerAsync();
        await marco.ObtenerListaPorPapelAsync();

        var ahora = DateTimeOffset.UtcNow;
        var contractuales = Enumerable.Range(1, 6).Select(i => new DocumentoContractualPendienteDto(
            $"encargo-de-tratamiento-{i}", $"Contrato de encargo de tratamiento de datos personales ({i})", "2026-12-01",
            new string('a', 64))).ToList();
        using var terminos = gestor.State.RegisterOnPersisting(() =>
        {
            gestor.State.PersistAsJson("terminos", new AceptacionTerminosGate.EstadoGate(Usuario, "2026-12-01", ahora, true));
            gestor.State.PersistAsJson("contractual", new AceptacionContractualGate.EstadoGate(
                Usuario, ahora, contractuales, "2001:0db8:0000:0000:0000:ff00:0042:8329", Origen));
            gestor.State.PersistAsJson("antiforgery", new { Value = new string('t', 200), FormFieldName = "__RequestVerificationToken" });
            return Task.CompletedTask;
        }, RenderMode.InteractiveServer);

        var almacen = new Almacen();
        using var renderer = new RendererDePrueba();
        await gestor.PersistStateAsync(almacen, renderer);

        var cifrado = new EphemeralDataProtectionProvider().CreateProtector("estado").ToTimeLimitedDataProtector()
            .Protect(JsonSerializer.SerializeToUtf8Bytes(almacen.Guardado), TimeSpan.FromMinutes(5));
        return (Convert.ToBase64String(cifrado).Length, almacen.Guardado);
    }

    private sealed class Mediador(int empresas) : IMediator
    {
        private static readonly string[] Actividades =
            ["Montajes Eléctricos", "Limpiezas Industriales", "Áridos y Hormigones", "Transportes", "Climatización", "Jardinería y Obra Pública", "Grúas"];

        private static readonly string[] Lugares =
            ["del Alto Tajo S.L.", "Peñarroya S.A.", "Hermanos Quílez S.L.U.", "de Levante Norte S. Coop.", "Vázquez y Ortuño S.L."];

        /// <summary>
        /// Lo que peor se comprime: identificadores al azar, nombres que no se parecen y todas con logo (los 16 caracteres de su
        /// versión). Con semilla, para que cada pasada mida lo mismo y las dos lecturas traigan las mismas Empresas.
        /// </summary>
        private IReadOnlyList<ClienteAutorizadoDto> Lista(bool porPapel)
        {
            var azar = new Random(20261227);
            var id = new byte[16];
            var logo = new byte[8];
            return
            [
                .. Enumerable.Range(0, empresas).Select(i =>
                {
                    azar.NextBytes(id);
                    azar.NextBytes(logo);
                    return new ClienteAutorizadoDto(
                        new Guid(id), $"{Actividades[i % Actividades.Length]} {Lugares[i % Lugares.Length]}", EsOrigen: i == 0, EsGestionadoPorOperacion: i > 0,
                        LogoVersion: Convert.ToHexStringLower(logo), EsCarteraGestorCae: true)
                    { Servicio = porPapel ? ServicioCae.Outbound : null };
                })
            ];
        }

        public Task<T> Send<T>(IRequest<T> request, CancellationToken cancellationToken = default) => request switch
        {
            ObtenerContextoMarcoQuery => Task.FromResult((T)(object)new ContextoMarcoDto(
                PerfilVocabularioTenant.Consultora, RotulosPrimeraPersona: false, EsAdministradorPlataforma: false, Lista(porPapel: false),
                OrdenGrupos: null, OrdenEnlaces: null, ParticipaEnIncorporacionCartera: true, Avatar: null)),
            ObtenerClientesAutorizadosQuery => Task.FromResult((T)Lista(porPapel: true)),
            _ => throw new NotSupportedException(request.GetType().Name)
        };

        public Task Send<T>(T request, CancellationToken cancellationToken = default) where T : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<T> CreateStream<T>(IStreamRequest<T> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<T>(T notification, CancellationToken cancellationToken = default) where T : INotification => Task.CompletedTask;
    }

    private sealed class UsuarioActual : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Usuario);
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("CoordinadorCae");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Origen);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private sealed class TenantActual : ITenantActual
    {
        public Guid? TenantId => Origen;
    }

    /// <summary>Con una Empresa elegida la clave de lectura lleva dos identificadores más.</summary>
    private sealed class Seleccion : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado { get; } = Guid.Parse("7c1e5b1a-93d4-4f0e-8a26-d5b90c37f1e8");
        public Guid? AsignacionOperacionIdSeleccionada { get; } = Guid.Parse("2fb6a0d3-5e8c-47b9-b1c4-60e7d92a8f35");
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }

    private sealed class Almacen : IPersistentComponentStateStore
    {
        public IReadOnlyDictionary<string, byte[]> Guardado { get; private set; } = new Dictionary<string, byte[]>();
        public Task<IDictionary<string, byte[]>> GetPersistedStateAsync() =>
            Task.FromResult<IDictionary<string, byte[]>>(new Dictionary<string, byte[]>());
        public Task PersistStateAsync(IReadOnlyDictionary<string, byte[]> state)
        {
            Guardado = new Dictionary<string, byte[]>(state);
            return Task.CompletedTask;
        }
        public bool SupportsRenderMode(IComponentRenderMode renderMode) => renderMode is InteractiveServerRenderMode;
    }

    // BL0006: el gestor real de estado persistido solo acepta un Renderer, por su Dispatcher (como en ContextoMarcoDelAmbitoTests).
#pragma warning disable BL0006
    private sealed class RendererDePrueba() : Renderer(new ServiceCollection().BuildServiceProvider(), NullLoggerFactory.Instance)
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        protected override void HandleException(Exception exception) => throw exception;
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
    }
#pragma warning restore BL0006
}
