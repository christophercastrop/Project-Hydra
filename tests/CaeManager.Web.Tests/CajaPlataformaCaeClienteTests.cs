using Bunit;
using CaeManager.Application.Clientes.Commands.GuardarAccesoPlataformaCae;
using CaeManager.Application.Clientes.Commands.GuardarPlataformaCaeCliente;
using CaeManager.Application.Clientes.Queries.ObtenerAccesosPlataformaCaeCliente;
using CaeManager.Application.Clientes.Queries.ObtenerPlataformaCaeCliente;
using CaeManager.Application.Clientes.Queries.RevelarContrasenaAccesoPlataformaCae;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Clientes.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Caja «Plataforma CAE» de Cliente 360 (maqueta del 17-10, decisión del 2026-10-18). Por rol: el Gestor CAE ve la
/// plataforma, el código de cliente y los accesos de cada Empresa; Consulta solo la plataforma y «Abrir portal» (el
/// servidor no le entrega los accesos); al Usuario de Cliente no se le pinta. La contraseña nunca llega al abrir la
/// ficha: «Mostrar» y «Copiar» la piden con un clic, y la mostrada se vuelve a ocultar sola a los 30 s.
/// </summary>
public partial class CajaPlataformaCaeClienteTests : BunitContext
{
    private static readonly Guid ClienteEmpresarialId = Guid.NewGuid();
    private static readonly Guid EmpresaId = Guid.NewGuid();
    private readonly RelojManual _reloj = new();

    // Plazo explícito de las esperas asíncronas: el por defecto de bUnit (1 s) es de pared y, con varios preflights a la vez en la
    // misma máquina, la continuación de la carga o del clic puede tardar más sin que el componente esté mal.
    private static readonly TimeSpan Plazo = TimeSpan.FromSeconds(10);

    public CajaPlataformaCaeClienteTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    private sealed class MediatorFalso : IMediator
    {
        public PlataformaCaeClienteDto? Plataforma { get; set; } =
            new(true, "Nalanda", "https://portal.example/acceso", "CLI-01") { Version = Guid.NewGuid() };

        /// <summary>null = lo que el servidor devuelve a Consulta (AutorizacionSecretosDeTenantBehavior).</summary>
        public IReadOnlyList<AccesoPlataformaCaeDto>? Accesos { get; set; } =
        [
            new(EmpresaId, "Empresa Propia S.L.", "b12345678", true, new DateTime(2026, 10, 1, 10, 0, 0, DateTimeKind.Utc), "Marta Gestora"),
        ];

        public bool AccesosPidenSegundoFactor { get; set; }
        public bool AccesosFallan { get; set; }

        /// <summary>Otra persona ganó la carrera del índice único: el guardado devuelve el conflicto del Command.</summary>
        public bool GuardadoEnConflicto { get; set; }
        public bool ConflictoDeVersion { get; set; }

        /// <summary>El validador rechaza la dirección escrita (ValidationBehavior lanza, no devuelve un Result).</summary>
        public bool DireccionRechazada { get; set; }

        public ListaSegura<object> Enviadas { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            object? respuesta = request switch
            {
                GuardarPlataformaCaeClienteCommand when DireccionRechazada => throw new FluentValidation.ValidationException(
                    [new FluentValidation.Results.ValidationFailure("UrlPortal", CaeManager.Application.Centros.CredencialesEnUrl.MensajeDeRechazo)]),
                GuardarPlataformaCaeClienteCommand when ConflictoDeVersion =>
                    Result.Fallo(Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Otra persona modificó esta plataforma CAE mientras lo editabas.")),
                GuardarPlataformaCaeClienteCommand => GuardadoEnConflicto
                    ? Result.Fallo(Error.Crear(GuardarPlataformaCaeClienteCommand.CodigoConflicto, "Otra persona acaba de registrar la plataforma."))
                    : Result.Exito(),
                GuardarAccesoPlataformaCaeCommand => GuardadoEnConflicto
                    ? Result.Fallo(Error.Crear(GuardarAccesoPlataformaCaeCommand.CodigoConflicto, "Otra persona acaba de dar de alta este acceso."))
                    : Result.Exito(),
                ObtenerPlataformaCaeClienteQuery => Plataforma,
                ObtenerAccesosPlataformaCaeClienteQuery when AccesosPidenSegundoFactor =>
                    throw new SegundoFactorRequeridoParaCredencialesException(),
                ObtenerAccesosPlataformaCaeClienteQuery when AccesosFallan =>
                    throw new InvalidOperationException("Fallo simulado de los accesos."),
                ObtenerAccesosPlataformaCaeClienteQuery => Accesos,
                RevelarContrasenaAccesoPlataformaCaeQuery => new ContrasenaAccesoPlataformaCaeDto("s3cr3ta-del-portal"),
                _ => throw new NotSupportedException($"Consulta no prevista: {request.GetType().Name}."),
            };
            return Task.FromResult((TResponse)respuesta!);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private int _avisosDeCarga;

    private IRenderedComponent<CajaPlataformaCaeCliente> Montar(
        MediatorFalso mediador, string rol = Roles.GestorCae, bool interactivo = true, bool cargar = true)
    {
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddSingleton<TimeProvider>(_reloj);
        Services.AddLocalization();
        this.ConRolDeEscritura(rol);
        SetRendererInfo(new RendererInfo(interactivo ? "Server" : "Static", isInteractive: interactivo));
        return Render<CajaPlataformaCaeCliente>(p => p
            .Add(c => c.ClienteEmpresarialId, ClienteEmpresarialId)
            .Add(c => c.Cargar, cargar)
            .Add(c => c.AlCargar, () => _avisosDeCarga++));
    }

    private static void Guardar(IRenderedComponent<CajaPlataformaCaeCliente> cut) =>
        cut.FindAll("button").Last(b => b.TextContent.Contains("Guardar", StringComparison.Ordinal)).Click();

    /// <summary>
    /// Tras un <c>WaitForAssertionAsync</c> el renderizador puede seguir ocupado: el <c>Click()</c> síncrono solo encola el evento y
    /// buscar a continuación lo que abre falla. Aquí se espera a que el clic y su repintado terminen.
    /// </summary>
    private static Task PulsarAsync(IRenderedComponent<CajaPlataformaCaeCliente> cut, string selector) =>
        cut.Find(selector).ClickAsync(new MouseEventArgs());

    private static Task GuardarAsync(IRenderedComponent<CajaPlataformaCaeCliente> cut) =>
        cut.FindAll("button").Last(b => b.TextContent.Contains("Guardar", StringComparison.Ordinal)).ClickAsync(new MouseEventArgs());

    [Fact]
    public async Task Mientras_la_pagina_no_habilita_la_carga_no_consulta_nada()
    {
        var mediador = new MediatorFalso();

        var cut = Montar(mediador, cargar: false);

        mediador.Enviadas.Should().BeEmpty(
            "la página aún lee su cadena sobre el mismo DbContext del circuito: dos consultas a la vez fallan");
        cut.Markup.Should().NotContain("Nalanda");
        _avisosDeCarga.Should().Be(0);

        cut.Render(p => p.Add(c => c.Cargar, true));

        await cut.WaitForAssertionAsync(() => cut.Find("[data-plataforma-nombre]").TextContent.Should().Be("Nalanda"), Plazo);
        mediador.Enviadas.Select(e => e.GetType()).Should().Equal(
            typeof(ObtenerPlataformaCaeClienteQuery), typeof(ObtenerAccesosPlataformaCaeClienteQuery));
        _avisosDeCarga.Should().Be(1, "la caja avisa una sola vez, al terminar su lectura");
    }

    [Fact]
    public void Volver_a_habilitar_la_carga_del_mismo_Cliente_avisa_sin_volver_a_consultar()
    {
        var mediador = new MediatorFalso();
        var cut = Montar(mediador);
        var consultas = mediador.Enviadas.Count;

        cut.Render(p => p.Add(c => c.Cargar, false));
        cut.Render(p => p.Add(c => c.Cargar, true));

        mediador.Enviadas.Should().HaveCount(consultas);
        _avisosDeCarga.Should().Be(2, "la página espera el aviso aunque no haya nada nuevo que leer");
    }

    private static MediatorFalso ConDireccionOculta() => new()
    {
        Plataforma = new(true, "Nalanda", null, "CLI-01") { Version = Guid.NewGuid(), UrlPortalOculto = true }
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_la_direccion_oculta_dice_el_motivo_y_solo_la_vacia_si_se_marca_quitarla(bool quitar)
    {
        var mediador = ConDireccionOculta();
        var cut = Montar(mediador);
        cut.Find("[data-portal-oculto]").TextContent.Should()
            .Be("Hay una dirección del portal guardada que no mostramos porque puede incluir un usuario o una contraseña.");
        cut.Find("[data-editar-plataforma]").Click();
        cut.Find("input").Input("Dokify");
        cut.Find("input").Blur();
        if (quitar) cut.Find("[data-quitar-direccion]").Change(true);

        Guardar(cut);

        await cut.WaitForAssertionAsync(() => mediador.Enviadas.OfType<GuardarPlataformaCaeClienteCommand>().Should().ContainSingle()
            .Which.Should().Match<GuardarPlataformaCaeClienteCommand>(c => c.Nombre == "Dokify" && c.UrlPortal == null && c.CambiarUrlPortal == quitar), Plazo);
    }

    [Fact]
    public async Task Con_la_direccion_oculta_escribir_solo_espacios_sin_marcar_quitar_no_la_borra()
    {
        var mediador = ConDireccionOculta();
        var cut = Montar(mediador);
        cut.Find("[data-editar-plataforma]").Click();
        cut.Find("input[type=url]").Input("   ");
        cut.Find("input[type=url]").Blur();

        Guardar(cut);

        await cut.WaitForAssertionAsync(() => mediador.Enviadas.OfType<GuardarPlataformaCaeClienteCommand>().Should().ContainSingle()
            .Which.Should().Match<GuardarPlataformaCaeClienteCommand>(c => c.UrlPortal == null && !c.CambiarUrlPortal), Plazo);
    }

    /// <summary>Este formulario no tiene campos de usuario ni contraseña: el motivo dice dónde se guardan.</summary>
    [Theory]
    [InlineData("es-ES", "La dirección del portal no puede llevar usuario, contraseña ni el signo «@». El usuario y la contraseña se guardan aparte, en el acceso de cada Empresa.")]
    [InlineData("ca-ES", "L'adreça del portal no pot portar usuari, contrasenya ni el signe «@». L'usuari i la contrasenya es desen a part, a l'accés de cada Empresa.")]
    public async Task Si_el_servidor_rechaza_la_direccion_el_formulario_sigue_abierto_y_dice_el_motivo(string idioma, string motivo)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo(idioma);
        try
        {
            var mediador = new MediatorFalso { DireccionRechazada = true };
            var cut = Montar(mediador);
            cut.Find("[data-editar-plataforma]").Click();
            cut.Find("input[type=url]").Input("https://usuario-ficticio:clave-ficticia@portal.example");
            cut.Find("input[type=url]").Blur();

            cut.FindAll("button").Last(b => b.TextContent.Trim() is "Guardar" or "Desa").Click();

            await cut.WaitForAssertionAsync(() => cut.Find("[role=alert]").TextContent.Should().Contain(motivo), Plazo);
            cut.Find("input[type=url]").Should().NotBeNull("el formulario no se cierra");
            mediador.Enviadas.OfType<GuardarPlataformaCaeClienteCommand>().Should().ContainSingle().Which.CambiarUrlPortal.Should().BeTrue();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task El_conflicto_de_version_avisa_cierra_relee_y_reenvia_la_version_actualizada()
    {
        var mediador = new MediatorFalso { ConflictoDeVersion = true };
        var versionLeida = mediador.Plataforma!.Version;
        var cut = Montar(mediador);
        var lecturas = mediador.Enviadas.OfType<ObtenerPlataformaCaeClienteQuery>().Count();
        cut.Find("[data-editar-plataforma]").Click();
        cut.Find("input").Input("Mi edición");
        var versionNueva = Guid.NewGuid();
        mediador.Plataforma = new(true, "Dokify", "https://dokify.example", "CLI-02") { Version = versionNueva };

        Guardar(cut);

        await cut.WaitForAssertionAsync(() =>
        {
            mediador.Enviadas.OfType<GuardarPlataformaCaeClienteCommand>().Should().ContainSingle()
                .Which.Version.Should().Be(versionLeida);
            mediador.Enviadas.OfType<ObtenerPlataformaCaeClienteQuery>().Should().HaveCount(lecturas + 1);
            cut.Find("[data-plataforma-nombre]").TextContent.Should().Be("Dokify");
            cut.FindAll("input").Should().BeEmpty("el formulario obsoleto se cierra");
            Services.GetRequiredService<ToastService>().Mensajes.Should()
                .ContainSingle(m => m.Mensaje.Contains("Otra persona modificó", StringComparison.Ordinal) && m.Tono == TonoToast.Error);
        }, Plazo);

        mediador.ConflictoDeVersion = false;
        await PulsarAsync(cut, "[data-editar-plataforma]");
        cut.Find("input").GetAttribute("value").Should().Be("Dokify");
        await cut.Find("input").InputAsync("Mi edición sobre Dokify");
        await GuardarAsync(cut);
        mediador.Enviadas.OfType<GuardarPlataformaCaeClienteCommand>().Last().Version.Should().Be(versionNueva);
    }

    [Fact]
    public async Task Tras_un_conflicto_al_guardar_la_plataforma_se_vuelve_a_leer_la_caja()
    {
        var mediador = new MediatorFalso { GuardadoEnConflicto = true };
        var cut = Montar(mediador);
        var lecturas = mediador.Enviadas.OfType<ObtenerPlataformaCaeClienteQuery>().Count();
        mediador.Plataforma = new PlataformaCaeClienteDto(true, "Dokify", "https://dokify.example", "CLI-02");

        cut.Find("[data-editar-plataforma]").Click();
        cut.Find("input").Input("Nalanda Pro");
        Guardar(cut);

        await cut.WaitForAssertionAsync(() =>
        {
            mediador.Enviadas.OfType<ObtenerPlataformaCaeClienteQuery>().Should().HaveCount(lecturas + 1);
            cut.Find("[data-plataforma-nombre]").TextContent.Should().Be("Dokify", "al reabrir, el modal parte de lo que guardó la otra persona");
            cut.Markup.Should().Contain("Otra persona acaba de registrar la plataforma.");
        }, Plazo);
    }

    [Fact]
    public async Task Tras_un_conflicto_al_guardar_un_acceso_se_vuelven_a_leer_los_accesos()
    {
        var mediador = new MediatorFalso { GuardadoEnConflicto = true };
        var cut = Montar(mediador);
        var lecturas = mediador.Enviadas.OfType<ObtenerAccesosPlataformaCaeClienteQuery>().Count();
        mediador.Accesos =
        [
            new(EmpresaId, "Empresa Propia S.L.", "otro-usuario", true, new DateTime(2026, 10, 18, 9, 0, 0, DateTimeKind.Utc), "Otra Gestora"),
        ];

        cut.Find($"[data-acceso-empresa='{EmpresaId}'] [data-editar-acceso]").Click();
        cut.Find("input").Input("nuevo-usuario");
        Guardar(cut);

        await cut.WaitForAssertionAsync(() => mediador.Enviadas.OfType<ObtenerAccesosPlataformaCaeClienteQuery>().Should().HaveCount(lecturas + 1), Plazo);
        cut.Find($"[data-acceso-empresa='{EmpresaId}']").TextContent.Should().Contain("otro-usuario");
    }

    private static void AbrirAcceso(IRenderedComponent<CajaPlataformaCaeCliente> cut) =>
        cut.Find($"[data-acceso-empresa='{EmpresaId}'] [data-editar-acceso]").Click();

    [Fact]
    public async Task Guardar_la_contrasena_sin_tocar_el_usuario_envia_el_usuario_nulo()
    {
        var mediador = new MediatorFalso();
        var cut = Montar(mediador);
        AbrirAcceso(cut);
        cut.Find("input[type=password]").Input("clave-ficticia");
        cut.Find("input[type=password]").Blur();

        Guardar(cut);

        await cut.WaitForAssertionAsync(() => mediador.Enviadas.OfType<GuardarAccesoPlataformaCaeCommand>().Should().ContainSingle()
            .Which.Should().Match<GuardarAccesoPlataformaCaeCommand>(c => c.Usuario == null && c.Contrasena == "clave-ficticia"), Plazo);
    }

    [Fact]
    public async Task En_un_acceso_sin_usuario_guardar_la_contrasena_envia_el_usuario_nulo()
    {
        var mediador = new MediatorFalso();
        mediador.Accesos = [mediador.Accesos![0] with { Usuario = null }];
        var cut = Montar(mediador);
        AbrirAcceso(cut);
        cut.Find("input[type=password]").Input("clave-ficticia");
        cut.Find("input[type=password]").Blur();

        Guardar(cut);

        await cut.WaitForAssertionAsync(() => mediador.Enviadas.OfType<GuardarAccesoPlataformaCaeCommand>().Should().ContainSingle()
            .Which.Should().Match<GuardarAccesoPlataformaCaeCommand>(c => c.Usuario == null && c.Contrasena == "clave-ficticia"), Plazo);
    }

    [Theory]
    [InlineData("usuario-nuevo")]
    [InlineData("")]
    public async Task Cambiar_o_vaciar_el_usuario_envia_lo_que_queda_en_el_campo(string escrito)
    {
        var mediador = new MediatorFalso();
        var cut = Montar(mediador);
        AbrirAcceso(cut);
        cut.Find("input").Input(escrito);
        cut.Find("input").Blur();

        Guardar(cut);

        await cut.WaitForAssertionAsync(() => mediador.Enviadas.OfType<GuardarAccesoPlataformaCaeCommand>().Should().ContainSingle()
            .Which.Usuario.Should().Be(escrito), Plazo);
    }

    [Fact]
    public async Task Tras_guardar_el_usuario_se_compara_con_lo_vuelto_a_leer()
    {
        var mediador = new MediatorFalso();
        var cut = Montar(mediador);
        AbrirAcceso(cut);
        cut.Find("input").Input("usuario-nuevo");
        cut.Find("input").Blur();
        mediador.Accesos = [mediador.Accesos![0] with { Usuario = "usuario-nuevo" }];
        Guardar(cut);
        await cut.WaitForAssertionAsync(() => cut.Find($"[data-acceso-empresa='{EmpresaId}']").TextContent.Should().Contain("usuario-nuevo"), Plazo);

        await PulsarAsync(cut, $"[data-acceso-empresa='{EmpresaId}'] [data-editar-acceso]");
        await cut.Find("input").InputAsync("b12345678");
        await cut.Find("input").BlurAsync();
        await GuardarAsync(cut);

        await cut.WaitForAssertionAsync(() => mediador.Enviadas.OfType<GuardarAccesoPlataformaCaeCommand>().Should().HaveCount(2), Plazo);
        mediador.Enviadas.OfType<GuardarAccesoPlataformaCaeCommand>().Last().Usuario.Should().Be("b12345678",
            "el usuario cargado es ya el nuevo, así que volver al anterior es un cambio");
    }

    [Fact]
    public void En_el_prerender_estatico_no_carga_nada_ni_deja_el_usuario_en_el_HTML()
    {
        var mediador = new MediatorFalso();

        var cut = Montar(mediador, interactivo: false);

        mediador.Enviadas.Should().BeEmpty("cargar en el prerender auditaría dos veces la lectura de los usuarios");
        cut.Markup.Should().NotContain("b12345678");
    }

    [Fact]
    public void Si_fallan_los_accesos_se_conservan_la_plataforma_y_abrir_portal()
    {
        var mediador = new MediatorFalso { AccesosFallan = true };

        var cut = Montar(mediador);

        cut.Find("[data-plataforma-nombre]").TextContent.Should().Be("Nalanda");
        cut.FindAll("[data-abrir-portal]").Should().ContainSingle();
        cut.FindAll("[data-accesos-error]").Should().ContainSingle();
        cut.FindAll("[data-acceso-empresa]").Should().BeEmpty();
    }

    [Fact]
    public void El_Gestor_CAE_ve_plataforma_portal_codigo_y_accesos_sin_que_viaje_la_contrasena()
    {
        var mediador = new MediatorFalso();

        var cut = Montar(mediador);

        cut.Find("[data-plataforma-nombre]").TextContent.Should().Be("Nalanda");
        var portal = cut.Find("[data-abrir-portal]");
        portal.GetAttribute("href").Should().Be("https://portal.example/acceso");
        portal.GetAttribute("rel").Should().Contain("noopener");
        cut.Find("[data-codigo-cliente]").TextContent.Should().Contain("CLI-01");
        var acceso = cut.Find($"[data-acceso-empresa='{EmpresaId}']");
        acceso.TextContent.Should().Contain("Empresa Propia S.L.").And.Contain("b12345678").And.Contain("Marta Gestora");
        cut.Find("[data-contrasena-valor]").TextContent.Should().Be("••••••••••");
        cut.Markup.Should().NotContain("s3cr3ta-del-portal");
        mediador.Enviadas.OfType<RevelarContrasenaAccesoPlataformaCaeQuery>().Should().BeEmpty(
            "abrir la ficha no descifra ninguna contraseña ni deja rastro en la auditoría");
    }

    [Fact]
    public void Consulta_ve_solo_la_plataforma_y_abrir_portal()
    {
        var mediador = new MediatorFalso { Accesos = null };

        var cut = Montar(mediador, Roles.Consulta);

        cut.Find("[data-plataforma-nombre]").TextContent.Should().Be("Nalanda");
        cut.FindAll("[data-abrir-portal]").Should().ContainSingle();
        cut.FindAll("[data-codigo-cliente]").Should().BeEmpty();
        cut.FindAll("[data-acceso-empresa]").Should().BeEmpty();
        cut.FindAll("[data-editar-plataforma]").Should().BeEmpty();
        cut.Markup.Should().NotContain("CLI-01");
    }

    [Fact]
    public void Al_Usuario_de_Cliente_no_se_le_pinta_la_caja()
    {
        var mediador = new MediatorFalso { Plataforma = null, Accesos = null };

        var cut = Montar(mediador, Roles.Cliente);

        cut.FindAll(".tarjeta-titulo").Should().BeEmpty();
        cut.Markup.Should().NotContain("Plataforma CAE");
        mediador.Enviadas.OfType<ObtenerAccesosPlataformaCaeClienteQuery>().Should().BeEmpty();
    }

    [Fact]
    public void Sin_plataforma_registrada_el_Gestor_CAE_ve_el_vacio_y_registrar()
    {
        var mediador = new MediatorFalso { Plataforma = new PlataformaCaeClienteDto(false, null, null, null) };

        var cut = Montar(mediador);

        cut.FindAll("[data-plataforma-sin-registrar]").Should().ContainSingle();
        cut.Find("[data-editar-plataforma]").TextContent.Should().Contain("Registrar");
        mediador.Enviadas.OfType<ObtenerAccesosPlataformaCaeClienteQuery>().Should().BeEmpty();
    }

    [Fact]
    public void Sin_segundo_factor_los_accesos_invitan_a_activarlo()
    {
        var mediador = new MediatorFalso { AccesosPidenSegundoFactor = true };

        var cut = Montar(mediador);

        cut.FindAll("[data-accesos-requieren-2fa]").Should().ContainSingle();
        cut.FindAll("[data-acceso-empresa]").Should().BeEmpty();
        cut.Find("[data-plataforma-nombre]").TextContent.Should().Be("Nalanda");
    }

    [Fact]
    public async Task Mostrar_pide_la_contrasena_una_vez_y_se_oculta_sola_a_los_30_segundos()
    {
        var mediador = new MediatorFalso();
        var cut = Montar(mediador);

        cut.Find("[data-mostrar-contrasena]").Click();

        await cut.WaitForAssertionAsync(() => cut.Find("[data-contrasena-valor]").TextContent.Should().Be("s3cr3ta-del-portal"), Plazo);
        mediador.Enviadas.OfType<RevelarContrasenaAccesoPlataformaCaeQuery>().Should().ContainSingle()
            .Which.Should().Be(new RevelarContrasenaAccesoPlataformaCaeQuery(ClienteEmpresarialId, EmpresaId));

        _reloj.Avanzar(CajaPlataformaCaeCliente.TiempoContrasenaVisible - TimeSpan.FromSeconds(1));
        cut.Find("[data-contrasena-valor]").TextContent.Should().Be("s3cr3ta-del-portal");

        _reloj.Avanzar(TimeSpan.FromSeconds(1));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-contrasena-valor]").TextContent.Should().Be("••••••••••"), Plazo);
        cut.Markup.Should().NotContain("s3cr3ta-del-portal");
    }

    [Fact]
    public async Task Ocultar_antes_de_tiempo_no_vuelve_a_pedir_la_contrasena()
    {
        var mediador = new MediatorFalso();
        var cut = Montar(mediador);

        cut.Find("[data-mostrar-contrasena]").Click();
        await cut.WaitForAssertionAsync(() => cut.Find("[data-contrasena-valor]").TextContent.Should().Be("s3cr3ta-del-portal"), Plazo);
        cut.Find("[data-mostrar-contrasena]").Click();

        cut.Find("[data-contrasena-valor]").TextContent.Should().Be("••••••••••");
        mediador.Enviadas.OfType<RevelarContrasenaAccesoPlataformaCaeQuery>().Should().ContainSingle();
        _reloj.TemporizadoresVivos.Should().Be(0, "al ocultar se suelta el temporizador");
    }

    [Fact]
    public async Task Copiar_la_contrasena_usa_la_misma_peticion_auditada()
    {
        var mediador = new MediatorFalso();
        var cut = Montar(mediador);

        cut.Find("[data-contrasena] .boton-copiar").Click();

        await cut.WaitForAssertionAsync(() => mediador.Enviadas.OfType<RevelarContrasenaAccesoPlataformaCaeQuery>().Should().ContainSingle(), Plazo);
        cut.Find("[data-contrasena-valor]").TextContent.Should().Be("••••••••••", "copiar no la deja a la vista");
    }
}
