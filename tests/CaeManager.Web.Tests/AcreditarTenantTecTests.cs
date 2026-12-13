using System.Globalization;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Plataforma.Queries.ObtenerIdentidadPlataforma;
using CaeManager.Application.Tenants.Commands.MarcarParticipanteTec;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Application.Tenants.Queries.ObtenerTenantObjetivoSesion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.Plataforma.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public class AcreditarTenantTecTests : BunitContext
{
    private const string Cif = "B12345674";
    private const string Organizacion = "Logística Delta Sur";
    private readonly MediatorFalso _mediator = new();

    public AcreditarTenantTecTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<ToastService>();
        Services.AddSingleton<IMediator>(_mediator);
    }

    [Theory]
    [InlineData(null, false, "sin-sesion")]
    [InlineData(CapacidadPrivilegio.SoporteLectura, false, "sin-sesion")]
    [InlineData(CapacidadPrivilegio.Aprovisionamiento, true, "impersonacion")]
    public void Sin_aprovisionamiento_o_con_impersonacion_no_consulta_el_Tenant_ni_ofrece_acciones(
        CapacidadPrivilegio? capacidad, bool impersonacion, string estado)
    {
        _mediator.Capacidad = capacidad;
        _mediator.Simulado = impersonacion ? Guid.NewGuid() : null;

        var cut = Render<AcreditarTenantTec>();

        cut.Find($"[data-estado='{estado}']");
        cut.FindAll("input, button, [data-campo=tenant]").Should().BeEmpty();
        cut.FindAll("a[href='/plataforma/abrir-aprovisionamiento']").Should().HaveCount(impersonacion ? 0 : 1);
        _mediator.Enviados.Should().ContainSingle().Which.Should().BeOfType<ObtenerIdentidadPlataformaQuery>();
    }

    [Fact]
    public void Sin_Tenant_activo_resuelto_no_ofrece_acciones()
    {
        _mediator.Tenant = null;
        var cut = Render<AcreditarTenantTec>();

        cut.Find("[data-estado=tenant-no-resuelto]");
        cut.FindAll("input, button, [data-campo=tenant]").Should().BeEmpty();
        _mediator.Enviados.OfType<ObtenerTenantObjetivoSesionQuery>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(typeof(ObtenerIdentidadPlataformaQuery))]
    [InlineData(typeof(ObtenerTenantObjetivoSesionQuery))]
    public async Task La_carga_bloquea_el_formulario_y_el_reintento_vuelve_a_comprobar_la_sesion(Type consulta)
    {
        var espera = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediator.PrimeraCarga = (consulta, espera.Task);
        var cut = Render<AcreditarTenantTec>();

        cut.Find(".esqueleto-lista[aria-busy=true]");
        cut.FindAll("input, button, [data-estado], [role=alert]").Should().BeEmpty();
        espera.SetException(new InvalidOperationException());
        cut.WaitForAssertion(() => cut.Find("[role=alert]").TextContent.Should().Contain("No pudimos comprobar"));
        cut.FindAll("input, [data-campo=tenant]").Should().BeEmpty();

        _mediator.Capacidad = null;
        await cut.Find("button").ClickAsync(new MouseEventArgs());
        cut.Find("[data-estado=sin-sesion]");
        _mediator.Enviados.OfType<ObtenerIdentidadPlataformaQuery>().Should().HaveCount(2);
    }

    [Theory]
    [InlineData("")]
    [InlineData("B12345675")]
    [InlineData("12345678A")]
    public async Task Un_identificador_invalido_no_se_envia_y_el_error_se_borra_al_editar(string valor)
    {
        var cut = await PrepararAsync(valor);
        await cut.Find("button").ClickAsync(new MouseEventArgs());

        cut.Find("input[aria-invalid=true]");
        cut.Find("[role=alert]").TextContent.Should().Contain("Indica un CIF o NIF válido");
        _mediator.Comandos.Should().BeEmpty();
        await EscribirAsync(cut, Cif);
        cut.FindAll("[role=alert]").Should().BeEmpty();
    }

    [Fact]
    public async Task La_confirmacion_es_explicita_y_se_pierde_al_cambiar_el_identificador()
    {
        var cut = Render<AcreditarTenantTec>();
        var enviar = cut.FindComponent<Boton>().Instance.OnClick;
        await EscribirAsync(cut, Cif);
        cut.Find("button").HasAttribute("disabled").Should().BeTrue();
        await cut.InvokeAsync(() => enviar.InvokeAsync());

        await cut.Find("input[type=checkbox]").ChangeAsync(new ChangeEventArgs { Value = true });
        cut.Find("button").HasAttribute("disabled").Should().BeFalse();
        await EscribirAsync(cut, "12345678Z");
        cut.Find("input[type=checkbox]").HasAttribute("checked").Should().BeFalse();
        cut.Find("button").HasAttribute("disabled").Should().BeTrue();
        await cut.InvokeAsync(() => enviar.InvokeAsync());
        _mediator.Comandos.Should().BeEmpty();
    }

    [Fact]
    public async Task Dos_eventos_de_envio_solo_acreditan_una_vez_y_el_formulario_se_bloquea()
    {
        var respuesta = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediator.Respuesta = respuesta.Task;
        var cut = await PrepararAsync(Cif);
        var enviar = cut.FindComponent<Boton>().Instance.OnClick;

        var primero = cut.InvokeAsync(() => enviar.InvokeAsync());
        var segundo = cut.InvokeAsync(() => enviar.InvokeAsync());
        cut.WaitForAssertion(() => cut.FindAll("input, button").Should().HaveCount(3)
            .And.OnlyContain(c => c.HasAttribute("disabled")));
        respuesta.SetResult(Result.Exito());
        await Task.WhenAll(primero, segundo);
        cut.Find("[data-estado=acreditada]");
        await cut.InvokeAsync(() => enviar.InvokeAsync());
        _mediator.Comandos.Should().ContainSingle().Which.CifPropietario.Should().Be(Cif);
    }

    [Theory]
    [InlineData("es-ES", Cif, "Organización activa", "He verificado", "no podrás cambiar", "línea de Acredita vigente", "Organización acreditada")]
    [InlineData("ca-ES", "12345678Z", "Organització activa", "He verificat", "no podràs canviar", "línia d’Acredita vigent", "Organització acreditada")]
    public async Task Muestra_la_organizacion_en_solo_lectura_y_las_consecuencias_y_acredita_sin_repetir_el_identificador(
        string cultura, string valor, string organizacion, string declaracion, string cambio, string linea, string exito)
    {
        var anterior = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
        try
        {
            var cut = await PrepararAsync(valor);
            cut.Find("[data-campo=tenant]").TextContent.Should().Be(Organizacion);
            cut.FindAll("input[type=text]").Should().ContainSingle();
            cut.Find(".contenedor-pagina").TextContent.Should().Contain(organizacion).And.Contain(declaracion);
            cut.Find("[role=note]").TextContent.Should().Contain(cambio).And.Contain(linea);
            cut.FindComponents<Boton>().Should().ContainSingle().Which.Instance.Variante.Should().Be(VarianteBoton.Primario);

            await cut.Find("button").ClickAsync(new MouseEventArgs());

            _mediator.Comandos.Should().ContainSingle().Which.CifPropietario.Should().Be(valor);
            cut.Find("[data-estado=acreditada]").TextContent.Should().Contain(exito).And.Contain(Organizacion);
            cut.Find("a[href='/configuracion/plataforma']");
            cut.FindAll("input, button").Should().BeEmpty();
            cut.Markup.Should().NotContain(valor);
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Theory]
    [InlineData("ParticipanteTec.NoAutorizado", "Solo una sesión de aprovisionamiento", "Només una sessió d’aprovisionament")]
    [InlineData("ParticipanteTec.CifNoValido", "Indica un CIF o NIF válido", "Indica un CIF o NIF vàlid")]
    [InlineData("ParticipanteTec.CifYaDeclarado", "Ese CIF ya consta", "Aquest CIF ja consta")]
    [InlineData("ParticipanteTec.CifYaDeclaradoEnLaOrganizacion", "Esta organización ya tiene", "Aquesta organització ja té")]
    [InlineData("Autorizacion.SoloLectura", "No se ha guardado nada. Vuelve a abrirla", "No s’ha desat res. Torna-la a obrir")]
    [InlineData("Autorizacion.SesionPrivilegiadaSoloLectura", "No se ha guardado nada. Vuelve a abrirla", "No s’ha desat res. Torna-la a obrir")]
    [InlineData("Autorizacion.AprovisionamientoFueraDelTenantObjetivo", "No se ha guardado nada. Vuelve a abrirla", "No s’ha desat res. Torna-la a obrir")]
    [InlineData("Desconocido", "No sabemos si", "No sabem si")]
    [InlineData(null, "No sabemos si", "No sabem si")]
    public async Task Cada_fallo_se_traduce_sin_exponer_el_mensaje_del_servidor_y_permite_reintentar(
        string? codigo, string castellano, string catalan)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            foreach (var (cultura, texto) in new[] { ("es-ES", castellano), ("ca-ES", catalan) })
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
                _mediator.Respuesta = codigo is null
                    ? Task.FromException<Result>(new InvalidOperationException(Cif))
                    : Task.FromResult(Result.Fallo(Error.Crear(codigo, Cif)));
                var cut = await PrepararAsync(Cif);
                await cut.Find("button").ClickAsync(new MouseEventArgs());

                cut.Find("[role=alert]").TextContent.Should().Contain(texto).And.NotContain(Cif);
                cut.Find("button").HasAttribute("disabled").Should().BeTrue();
                _mediator.Respuesta = Task.FromResult(Result.Exito());
                await cut.Find("input[type=checkbox]").ChangeAsync(new ChangeEventArgs { Value = true });
                await cut.Find("button").ClickAsync(new MouseEventArgs());
                cut.Find("[data-estado=acreditada]");
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    private static async Task EscribirAsync(IRenderedComponent<AcreditarTenantTec> cut, string valor)
    {
        var campo = cut.Find("input[type=text]");
        _ = campo.InputAsync(new ChangeEventArgs { Value = valor });
        await campo.BlurAsync(new FocusEventArgs());
    }

    private async Task<IRenderedComponent<AcreditarTenantTec>> PrepararAsync(string valor)
    {
        var cut = Render<AcreditarTenantTec>();
        await EscribirAsync(cut, valor);
        await cut.Find("input[type=checkbox]").ChangeAsync(new ChangeEventArgs { Value = true });
        return cut;
    }

    private sealed class MediatorFalso : IMediator
    {
        public List<object> Enviados { get; } = [];
        public IEnumerable<MarcarTenantComoParticipanteTecCommand> Comandos => Enviados.OfType<MarcarTenantComoParticipanteTecCommand>();
        public CapacidadPrivilegio? Capacidad { get; set; } = CapacidadPrivilegio.Aprovisionamiento;
        public Guid? Simulado { get; set; }
        public ClienteAutorizadoDto? Tenant { get; set; } = new(Guid.NewGuid(), Organizacion, EsOrigen: false, LogoVersion: null);
        public (Type Consulta, Task Espera)? PrimeraCarga { get; set; }
        public Task<Result> Respuesta { get; set; } = Task.FromResult(Result.Exito());

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            if (PrimeraCarga is { } carga && request.GetType() == carga.Consulta)
            {
                PrimeraCarga = null;
                await carga.Espera;
            }
            object? respuesta = request switch
            {
                ObtenerIdentidadPlataformaQuery => new IdentidadPlataformaDto(Guid.NewGuid(), Simulado,
                    Capacidad is null ? TipoViaAcceso.Normal : TipoViaAcceso.SesionPrivilegiada, Guid.NewGuid(), Capacidad),
                ObtenerTenantObjetivoSesionQuery => Tenant,
                MarcarTenantComoParticipanteTecCommand => await Respuesta,
                _ => throw new InvalidOperationException($"Petición inesperada: {request.GetType().Name}"),
            };
            return (TResponse)respuesta!;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest
            => throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
