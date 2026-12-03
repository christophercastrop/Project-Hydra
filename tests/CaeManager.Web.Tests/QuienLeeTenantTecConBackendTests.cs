using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RestablecerLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Domain.Common;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Localization;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El adaptador de «Quién lee mis documentos» (B-09b) solo traduce: el lector se identifica por su Tenant TCE (deuda
/// terminológica: la interfaz lo llama <c>clienteEmpresarialId</c>), un Tenant TCE sin razón social única sale con un texto
/// neutro y no con un nombre inventado, y cada acción va al Command que le toca con ese mismo identificador.
/// </summary>
public class QuienLeeTenantTecConBackendTests
{
    private static readonly Guid Tce = Guid.NewGuid();
    private static readonly Guid SinNombre = Guid.NewGuid();

    private static QuienLeeDto Panorama() => new(
        new ConsentimientoVigenteDto(new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc), "v1", "Javier Lacasa"),
        [
            new TenantTceQuienLeeDto(Tce, "Logística Delta Sur S.A.", null, EstadoConfirmacionPar.Confirmado, 4,
                new DateTime(2026, 11, 12, 9, 30, 0, DateTimeKind.Utc),
                [
                    new ContratoQuienLeeDto(Guid.NewGuid(), Guid.NewGuid(), "Planta Norte", "Activo", new DateOnly(2026, 1, 1), null),
                    new ContratoQuienLeeDto(Guid.NewGuid(), Guid.NewGuid(), "Planta Norte", "Activo", new DateOnly(2026, 2, 1), null),
                    new ContratoQuienLeeDto(Guid.NewGuid(), Guid.NewGuid(), "Almacén Sur", "PendienteDeConfirmar", new DateOnly(2026, 3, 1), null),
                ]),
            new TenantTceQuienLeeDto(SinNombre, null, new DateTime(2026, 10, 1, 10, 0, 0, DateTimeKind.Utc), EstadoConfirmacionPar.SinDecidir,
                0, null, []),
        ]);

    [Fact]
    public async Task Traduce_el_panorama_sin_inventar_nombres_y_con_el_Tenant_TCE_como_identificador()
    {
        var mediador = new MediatorFalso { Panorama = Panorama() };

        var panorama = await new QuienLeeTenantTecConBackend(mediador, new TextosFalsos()).ObtenerAsync();

        panorama.Should().NotBeNull();
        panorama!.Autorizacion.Should().Be(new AutorizacionUnicaTec(true, new DateOnly(2026, 11, 10), "Javier Lacasa"));
        var lee = panorama.Clientes.Single(c => c.ClienteEmpresarialId == Tce);
        lee.Cliente.Should().Be("Logística Delta Sur S.A.");
        lee.ContratosActivos.Should().Be(2, "el pendiente de confirmar no es un contrato activo");
        lee.Centros.Should().Equal(["Planta Norte"]);
        lee.Trabajadores.Should().Be(4);
        lee.Vehiculos.Should().Be(0, "la lectura no incluye ningún documento de vehículo");
        lee.UltimaLectura.Should().NotBeNull();
        lee.RevocadoEl.Should().BeNull();
        var revocado = panorama.Clientes.Single(c => c.ClienteEmpresarialId == SinNombre);
        revocado.Cliente.Should().Be(TextosFalsos.Neutro);
        revocado.RevocadoEl.Should().Be(new DateOnly(2026, 10, 1));
    }

    [Fact]
    public async Task Sin_panorama_no_hay_nada_que_mostrar_y_sin_consentimiento_no_hay_fecha_ni_autor()
    {
        (await new QuienLeeTenantTecConBackend(new MediatorFalso(), new TextosFalsos()).ObtenerAsync()).Should().BeNull();

        var sinConsentimiento = new MediatorFalso { Panorama = Panorama() with { Consentimiento = null } };
        (await new QuienLeeTenantTecConBackend(sinConsentimiento, new TextosFalsos()).ObtenerAsync())!.Autorizacion
            .Should().Be(new AutorizacionUnicaTec(false, null, null));
    }

    [Fact]
    public async Task Cada_accion_va_a_su_Command_con_el_Tenant_TCE_y_un_fallo_es_Error()
    {
        var mediador = new MediatorFalso();
        var servicio = new QuienLeeTenantTecConBackend(mediador, new TextosFalsos());

        (await servicio.RevocarAsync(Tce)).Should().Be(ResultadoAccionTec.Hecho);
        (await servicio.AutorizarAsync(Tce)).Should().Be(ResultadoAccionTec.Hecho);

        mediador.Enviados.Should().HaveCount(2);
        mediador.Enviados[0].Should().Be(new RevocarLecturaTenantTceCommand(Tce));
        mediador.Enviados[1].Should().Be(new RestablecerLecturaTenantTceCommand(Tce));

        mediador.Resultado = Result.Fallo(Error.Crear("X", "fallo"));
        (await servicio.RevocarAsync(Tce)).Should().Be(ResultadoAccionTec.Error);
    }

    [Fact]
    public async Task Conceder_no_envia_ningun_Command_y_responde_no_disponible_hasta_el_texto_aprobado()
    {
        var mediador = new MediatorFalso();
        var servicio = new QuienLeeTenantTecConBackend(mediador, new TextosFalsos());

        (await servicio.ConcederAutorizacionUnicaAsync()).Should().Be(ResultadoAccionTec.NoDisponible);

        mediador.Enviados.Should().BeEmpty("sin el texto legal aprobado (B-09c) no se crea ningún consentimiento");
    }

    private sealed class TextosFalsos : IStringLocalizer<TextosInboundTenantTec>
    {
        public const string Neutro = "texto neutro";

        public LocalizedString this[string name] => new(name, name == "QlClienteSinNombre" ? Neutro : name);

        public LocalizedString this[string name, params object[] arguments] => this[name];

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }

    private sealed class MediatorFalso : IMediator
    {
        public QuienLeeDto? Panorama { get; init; }
        public Result Resultado { get; set; } = Result.Exito();
        public List<object> Enviados { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is ObtenerQuienLeeQuery)
                return Task.FromResult((TResponse)(object?)Panorama!);
            Enviados.Add(request);
            return Task.FromResult((TResponse)(object)Resultado);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
