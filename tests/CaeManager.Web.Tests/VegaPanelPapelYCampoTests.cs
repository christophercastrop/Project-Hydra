using Bunit;
using CaeManager.Application.AsistenteIa.Queries.PreguntarAlAsistente;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.AsistenteIa;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Web.Features.AsistenteIa;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests;

/// <summary>
/// El panel de Vega con la pestaña que la dejó abierta, según el papel activo, y la caja de texto después de enviar.
/// </summary>
public class VegaPanelPapelYCampoTests : BunitContext
{
    private static readonly Guid Tenant = Guid.NewGuid();

    private sealed class MediadorDePreguntas : IMediator
    {
        /// <summary>Tarda, como la de verdad: con todo síncrono el foco se pediría antes de pintar la caja nueva.</summary>
        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            return (TResponse)(object)(request switch
            {
                PreguntarAlAsistenteQuery => Result.Exito("Respuesta de prueba"),
                ObtenerClientesAutorizadosQuery => (IReadOnlyList<ClienteAutorizadoDto>)
                    [new ClienteAutorizadoDto(Tenant, "Hotel Mirador", EsOrigen: true)],
                _ => throw new InvalidOperationException($"No se contempla {request.GetType().Name}."),
            });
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

    private readonly BunitJSModuleInterop _modulo;

    public VegaPanelPapelYCampoTests()
    {
        Services.AddLocalization();
        Services.AddSingleton<IActorAuditoria>(new ActorDeVegaDePrueba());
        Services.AddScoped<AsistenteIaService>();
        Services.AddScoped<DisponibilidadAsistente>();
        Services.AddSingleton<IOptions<AnthropicOptions>>(Options.Create(new AnthropicOptions()));
        Services.AddSingleton(new CaeManager.Infrastructure.DependencyInjection.MarcaAsistenteDePruebas());
        Services.AddSingleton<IMediator>(new MediadorDePreguntas());
        Services.AddSingleton<ISanitizadorHtmlService, GanssSanitizadorHtmlService>();
        Services.AddSingleton<IClienteActivoSeleccionado>(new SeleccionEmpresaGestionadaDePrueba(Tenant));
        Services.AddSingleton<ITenantActual>(new TenantEfectivoDePrueba(Tenant));
        AddAuthorization().SetAuthorized("laura.perez@consultora.es");
        _modulo = JSInterop.SetupModule("./js/vega.js");
        _modulo.Mode = JSRuntimeMode.Loose;
    }

    private void ConPapel(PapelActivo papel) =>
        Services.AddSingleton<ICurrentUserService>(new UsuarioDeVegaDePrueba(Tenant, papel));

    [Theory]
    [InlineData(PapelActivo.Inbound)]
    [InlineData(PapelActivo.OperacionQueYaNoAutoriza)]
    public async Task Sin_panel_que_ensenar_no_se_recupera_ni_se_marca_Vega_como_abierta(PapelActivo papel)
    {
        ConPapel(papel);
        _modulo.Setup<bool>("estaAbierto", _ => true).SetResult(true);

        var panel = Render<AsistenteIa>();
        await panel.InvokeAsync(() => panel.Instance.AlternarDesdeJs());

        panel.FindAll(".vega-panel").Should().BeEmpty();
        Services.GetRequiredService<AsistenteIaService>().Abierto.Should().BeFalse();
        _modulo.VerifyNotInvoke("estaAbierto");
        _modulo.VerifyNotInvoke("registrarAtajo");
        _modulo.VerifyNotInvoke("marcarAbierto");
    }

    [Fact]
    public void Con_un_papel_que_la_admite_la_pestana_que_la_dejo_abierta_la_recupera()
    {
        ConPapel(PapelActivo.Outbound);
        _modulo.Setup<bool>("estaAbierto", _ => true).SetResult(true);

        var panel = Render<AsistenteIa>();

        panel.WaitForElement(".vega-panel");
        panel.WaitForAssertion(() => _modulo.VerifyInvoke("marcarAbierto").Arguments.Should().Equal(true));
    }

    [Fact]
    public void Tras_enviar_la_caja_es_otra_se_prepara_de_nuevo_y_recupera_el_foco_si_esta_libre()
    {
        ConPapel(PapelActivo.Outbound);
        _modulo.Setup<bool>("estaAbierto", _ => true).SetResult(true);
        var panel = Render<AsistenteIa>();
        var antes = panel.WaitForElement("textarea.asistente-textarea").GetAttribute("blazor:elementreference");

        panel.Find("textarea.asistente-textarea").Input("¿Qué caduca este mes?");
        panel.Find("button.asistente-boton-enviar").Click();

        panel.WaitForAssertion(() =>
        {
            panel.Find("textarea.asistente-textarea").GetAttribute("blazor:elementreference")
                .Should().NotBeNullOrEmpty().And.NotBe(antes);
            _modulo.Invocations["prepararCampo"].Count.Should().Be(2);
            var foco = _modulo.VerifyInvoke("enfocarSiEstaLibre");
            foco.Arguments[0].Should().BeOfType<ElementReference>().Which.Id
                .Should().Be(panel.Find("textarea.asistente-textarea").GetAttribute("blazor:elementreference"), "el foco va a la caja nueva");
            foco.Arguments[1].Should().Be(false);
        });
    }
}
