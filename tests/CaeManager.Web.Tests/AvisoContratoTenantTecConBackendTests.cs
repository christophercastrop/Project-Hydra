using System.Security.Claims;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirContratoAccesoTec;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerAvisosContratoNuevo;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Web.Components.Inicio;
using CaeManager.Web.Features.Inbound;
using CaeManager.Web.Features.Inbound.TenantTec.Components;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El aviso de contrato nuevo con datos reales (B-09b): el adaptador traduce la Query sin inventar lo que la lectura
/// vinculada no da, trata una lectura denegada como «sin avisos», Confirmar va a <see cref="DecidirTenantTceCommand"/> (nunca a
/// un contrato concreto) y no hay camino a Rechazar, y el diálogo recorre solo los pares con pendientes.
/// </summary>
public sealed class AvisoContratoTenantTecConBackendTests : BunitContext
{
    private static readonly Guid Tce = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly Guid OtroTce = Guid.Parse("66666666-6666-6666-6666-666666666666");

    public AvisoContratoTenantTecConBackendTests()
    {
        // Sin ninguna ventana por delante, el aviso de contrato sale en cuanto llega su lectura.
        Services.AddScoped(_ => new CaeManager.Web.Features.Cumplimiento.VentanasObligatorias(null!));
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
    }

    private AvisoContratoTenantTecConBackend Adaptador(MediatorFalso mediador, bool participanteTec = true) =>
        new(mediador, new PuertaTec(participanteTec), Puerta, Services.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>());

    private readonly PuertaAccesoDatos Puerta = new();

    private sealed class PuertaTec(bool participanteTec) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(participanteTec && capacidad == CapacidadInbound.ParticipanteTec);
    }

    private static AvisoContratoNuevoDto Dto(Guid tce, string? nombre, params ContratoAvisoDto[] contratos) =>
        new(tce, nombre, contratos, TienePendientes: contratos.Any(c => c.PendienteDeConfirmar))
        {
            TenantTecId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            UsuarioId = Guid.Parse("33333333-3333-3333-3333-333333333333"),
        };

    private static void SoloConfirmaLoVisto(MediatorFalso mediador, AvisoContratoNuevoDto esperado)
    {
        var comando = mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<DecidirTenantTceCommand>().Which;
        comando.TenantTceId.Should().Be(esperado.TenantTceId);
        comando.Confirmar.Should().BeTrue();
        comando.AvisoVisto.Should().NotBeNull();
        comando.AvisoVisto!.UsuarioId.Should().Be(esperado.UsuarioId);
        comando.AvisoVisto!.TenantTecId.Should().Be(esperado.TenantTecId);
        comando.AvisoVisto!.TenantTceId.Should().Be(esperado.TenantTceId);
        comando.AvisoVisto!.Nombre.Should().Be(esperado.Nombre);
        comando.AvisoVisto!.TienePendientes.Should().BeTrue();
        comando.AvisoVisto!.Contratos.Should().Equal(esperado.Contratos);
    }

    private static ContratoAvisoDto Contrato(Guid centro, string? centroNombre, DateOnly inicio, DateOnly? fin, bool pendiente = true) =>
        new(Guid.NewGuid(), centro, centroNombre, inicio, fin, pendiente);

    // ---- Adaptador ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Pendientes_traduce_el_par_con_sus_Centros_y_su_vigencia_sin_inventar_lo_que_no_da_la_lectura()
    {
        var planta = Guid.NewGuid();
        var mediador = new MediatorFalso
        {
            Avisos =
            [
                Dto(Tce, "Logística Delta Sur S.A.",
                    Contrato(planta, "Planta Norte", new DateOnly(2026, 12, 1), new DateOnly(2027, 5, 31)),
                    Contrato(planta, "Planta Norte", new DateOnly(2027, 1, 1), new DateOnly(2027, 11, 30)),
                    Contrato(Guid.NewGuid(), null, new DateOnly(2027, 2, 1), new DateOnly(2027, 3, 1))),
                Dto(OtroTce, null, Contrato(Guid.NewGuid(), "Almacén Sur", new DateOnly(2026, 12, 15), null)),
            ],
        };

        var avisos = await Adaptador(mediador).PendientesAsync();

        avisos.Should().HaveCount(2);
        var delta = avisos[0];
        (delta.ClienteEmpresarialId, delta.Cliente, delta.Iniciales, delta.Contratos)
            .Should().Be((Tce, "Logística Delta Sur S.A.", "LD", 3));
        delta.Vigencia.Should().Be("01/12/2026 – 30/11/2027");
        delta.Centros.Select(c => c.Nombre).Should().Equal(["Planta Norte"], "un Centro sin nombre no se inventa y no se repite");
        delta.Centros[0].PendienteDeConfirmar.Should().BeNull("con un solo estado el aviso sigue agrupando por Centro");
        delta.Centros[0].Vigencia.Should().BeNull();
        (delta.Fecha, delta.Por, delta.Tipo, delta.Actividades, delta.Entran, delta.DocumentosAportados, delta.DocumentosPedidos)
            .Should().Be(((DateOnly?)null, (string?)null, (string?)null, (string?)null, (string?)null, (int?)null, (int?)null));
        delta.Centros[0].Should().BeEquivalentTo(new { Direccion = (string?)null, Cupo = (int?)null, Requisitos = (int?)null });

        avisos[1].Cliente.Should().NotBeNullOrWhiteSpace("un Tenant TCE sin razón social única sale con el texto neutro");
        avisos[1].Vigencia.Should().Be("Desde el 15/12/2026");
    }

    [Fact]
    public async Task Sin_ParticipanteTec_no_pregunta_a_la_Query_y_devuelve_sin_avisos()
    {
        // El Inicio monta el aviso para todos los usuarios: quien no es Administrador del lado TEC no debe provocar un fallo
        // SinCapacidad por carga (LoggingBehavior lo cuenta en la ventana de salud operativa).
        var mediador = new MediatorFalso { Avisos = [Dto(Tce, "Logística Delta Sur S.A.", Contrato(Guid.NewGuid(), "Planta Norte", new DateOnly(2026, 12, 1), null))] };

        (await Adaptador(mediador, participanteTec: false).PendientesAsync()).Should().BeEmpty();
        mediador.Lecturas.Should().Be(0, "sin la capacidad ni se pregunta");

        (await Adaptador(mediador).PendientesAsync()).Should().ContainSingle("control positivo: con la capacidad sí se pregunta");
        mediador.Lecturas.Should().Be(1);
    }

    [Fact]
    public async Task La_comprobacion_de_la_capacidad_va_por_la_PuertaAccesoDatos()
    {
        // La capacidad lee de la base fuera de MediatR (el rol por operación): sin la puerta chocaría con las Queries del Inicio.
        var puertaDelCircuito = new PuertaAccesoDatos();
        var sonda = new PuertaQueSondea(puertaDelCircuito);
        var adaptador = new AvisoContratoTenantTecConBackend(new MediatorFalso(), sonda, puertaDelCircuito,
            Services.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>());

        await adaptador.PendientesAsync();

        sonda.Llamadas.Should().Be(1);
        sonda.OtroFlujoEntroMientrasTanto.Should().BeFalse("quien comprueba la capacidad tiene la puerta: otro flujo espera a que salga");
    }

    private sealed class PuertaQueSondea(PuertaAccesoDatos puerta) : IAutorizacionInbound
    {
        public int Llamadas { get; private set; }
        public bool OtroFlujoEntroMientrasTanto { get; private set; }

        public async Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken)
        {
            Llamadas++;
            // Otro flujo de verdad: sin heredar la marca de reentrada de la puerta, que viaja en el contexto de ejecución.
            Task otro;
            using (ExecutionContext.SuppressFlow())
                otro = Task.Run(() => puerta.EjecutarAsync(() => Task.CompletedTask), cancellationToken);
            await Task.Delay(150, cancellationToken);
            OtroFlujoEntroMientrasTanto = otro.IsCompleted;
            return true;
        }
    }
    [Fact]
    public void El_aviso_se_registra_como_componente_del_Inicio_de_Inbound()
    {
        var servicios = new ServiceCollection();

        InboundServicios.Registrar(servicios);

        servicios.Where(d => d.ServiceType == typeof(ComponenteDeInicio)).Select(d => d.ImplementationInstance).OfType<ComponenteDeInicio>()
            .Should().ContainSingle(c => c.Componente == typeof(AvisoContratoNuevoAlInicio));
    }

    [Theory]
    [MemberData(nameof(LecturasDenegadas))]
    public async Task Una_lectura_denegada_es_sin_avisos_y_no_un_error(string codigo)
    {
        var mediador = new MediatorFalso { Lectura = Result.Fallo<IReadOnlyList<AvisoContratoNuevoDto>>(Error.Crear(codigo, "no")) };

        (await Adaptador(mediador).PendientesAsync()).Should().BeEmpty();
    }

    public static TheoryData<string> LecturasDenegadas() => new()
    {
        // Las dos denegaciones que la Query responde como fallo (las de la autoridad del par son una lista vacía):
        // un Tenant sin ParticipanteTec…
        AutorizacionInboundErrores.SinCapacidad.Codigo,
        // …y el encargo no pleno, que ExclusionesDelEncargoBehavior corta antes del handler.
        ErroresEncargoAdministracion.ActoExcluido.Codigo,
    };

    [Fact]
    public async Task Confirmar_decide_el_par_con_el_Command_real_y_no_hay_camino_a_rechazarlo()
    {
        var dto = Dto(Tce, "Logística Delta Sur", Contrato(Guid.NewGuid(), "Planta Norte", new DateOnly(2026, 12, 1), null));
        var mediador = new MediatorFalso { Avisos = [dto] };
        var adaptador = Adaptador(mediador);
        var aviso = (await adaptador.PendientesAsync()).Single();

        (await adaptador.ConfirmarAsync(aviso)).Should().Be(ResultadoAccionTec.Hecho);

        SoloConfirmaLoVisto(mediador, dto);
        mediador.Enviados.Should().NotContain(e => e is DecidirContratoAccesoTecCommand, "el rechazo de un contrato concreto es final");
        typeof(IAvisoContratoTenantTec).GetMethods().Select(m => m.Name).Should().NotContain(n => n.Contains("Rechazar"),
            "el rechazo del par no se ofrece mientras la UI no lo pueda deshacer");
    }

    [Theory]
    [MemberData(nameof(Denegaciones))]
    public async Task Una_denegacion_del_Command_no_se_da_por_hecha(string codigo)
    {
        var dto = Dto(Tce, "Logística Delta Sur", Contrato(Guid.NewGuid(), "Planta Norte", new DateOnly(2026, 12, 1), null));
        var mediador = new MediatorFalso { Avisos = [dto], Resultado = Result.Fallo<DecisionTenantTceDto>(Error.Crear(codigo, "no")) };
        var adaptador = Adaptador(mediador);
        var aviso = (await adaptador.PendientesAsync()).Single();

        (await adaptador.ConfirmarAsync(aviso)).Should().Be(ResultadoAccionTec.Error);
        SoloConfirmaLoVisto(mediador, dto);
    }

    [Fact]
    public async Task El_adaptador_no_confirma_sin_la_lectura_original_o_con_otro_Tenant_TCE()
    {
        var dto = Dto(Tce, "Logística Delta Sur", Contrato(Guid.NewGuid(), "Planta Norte", new DateOnly(2026, 12, 1), null));
        var mediador = new MediatorFalso { Avisos = [dto] };
        var adaptador = Adaptador(mediador);
        var visto = (await adaptador.PendientesAsync()).Single();
        (await adaptador.ConfirmarAsync(Aviso(Tce, "Logística Delta Sur"))).Should().Be(ResultadoAccionTec.Error);
        (await adaptador.ConfirmarAsync(visto with { ClienteEmpresarialId = OtroTce })).Should().Be(ResultadoAccionTec.Error);
        mediador.Enviados.Should().BeEmpty();
    }

    public static TheoryData<string> Denegaciones() => new()
    {
        // B9-2: el Administrador de un Operador CAE externo, con encargo pleno incluido.
        DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia.Codigo,
        // Un contrato o par ya decidido: otro Administrador respondió antes.
        DecisionesTenantTecErrores.YaDecidido.Codigo,
        // Otro Tenant TEC, o un Tenant TCE sin contratos con este.
        ConsentimientoLecturaErrores.SinContratoVinculado.Codigo,
    };

    // ---- Componente ---------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("es-ES", "Activo", "Pendiente de aceptar", "Centro sin nombre disponible")]
    [InlineData("ca-ES", "Actiu", "Pendent d'acceptar", "Centre sense nom disponible")]
    public void El_aviso_mixto_distingue_cada_contrato_aunque_compartan_Centro_o_falte_su_nombre(
        string idioma, string activo, string pendiente, string sinNombre)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(idioma);
            var planta = Guid.NewGuid();
            var inicio = new DateOnly(2026, 12, 1);
            var mediador = new MediatorFalso
            {
                Avisos = [Dto(Tce, "Logística Delta Sur",
                    Contrato(planta, "Planta Norte", inicio, null, pendiente: false),
                    Contrato(planta, "Planta Norte", inicio.AddDays(1), null),
                    Contrato(Guid.NewGuid(), null, inicio.AddDays(2), null))],
            };
            Services.AddScoped<IAvisoContratoTenantTec>(_ => Adaptador(mediador));

            var filas = Render<AvisoContratoNuevoAlInicio>().FindAll("[role=dialog] section");

            filas.Select(f => f.QuerySelector("h3")!.TextContent).Should().Equal(["Planta Norte", "Planta Norte", sinNombre]);
            filas.Select(f => f.QuerySelector("[data-pieza=pastilla]")!.TextContent.Trim()).Should().Equal([activo, pendiente, pendiente]);
            filas[0].TextContent.Should().Contain("01/12/2026");
            filas[1].TextContent.Should().Contain("02/12/2026");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public void El_aviso_con_lo_que_da_la_lectura_omite_las_filas_sin_dato_en_vez_de_dejarlas_vacias()
    {
        Services.AddScoped<IAvisoContratoTenantTec, AvisoContratoTenantTecSinBackend>();
        var aviso = new AvisoContratoTec(Tce, "Logística Delta Sur S.A.", "LD", null, null, 2, null, "Desde el 01/12/2026",
            null, null, [new CentroAvisoTec("Planta Norte", null, null, null, [])], null, null, TienePendientes: true);

        var dialogo = Render<AvisoContratoNuevo>(p => p.Add(x => x.Aviso, aviso).Add(x => x.Visible, true)).Find("[role=dialog]");

        dialogo.TextContent.Should().Contain("Logística Delta Sur S.A. te ha dado de alta 2 contratos de acceso");
        dialogo.TextContent.Should().Contain("Desde el 01/12/2026");
        dialogo.TextContent.Should().Contain("Planta Norte");
        dialogo.QuerySelectorAll("section [data-pieza=pastilla]").Should().BeEmpty();
        dialogo.QuerySelectorAll("dt").Select(d => d.TextContent).Should().Equal(["Vigencia"]);
        // La advertencia general de lectura sí menciona los requisitos, sin afirmar cuántos tiene un Centro.
        var lectura = Services.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>()["McConfirmarLectura"].Value;
        dialogo.TextContent.Should().Contain(lectura);
        dialogo.TextContent.Replace(lectura, "", StringComparison.Ordinal).Should()
            .NotContain("requisitos").And.NotContain("documentos de la Empresa").And.NotContain(", por ");
        Botones(dialogo).Should().Contain(["Más tarde", "Confirmar"]).And.NotContain("Rechazar");
    }

    // ---- Aviso que engancha el Inicio ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("es-ES", "Si la autorización de lectura está vigente", "documentos generales", "Trabajadores", "solo para los requisitos", "Más tarde")]
    [InlineData("ca-ES", "Si l’autorització de lectura és vigent", "documents generals", "Treballadors", "només per als requisits", "Més tard")]
    public async Task Antes_de_decidir_se_explica_la_misma_lectura_que_en_Mis_contratos_y_aplazar_no_decide(
        string idioma, string condicion, string generales, string trabajadores, string limites, string aplazar)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(idioma);
            var mediador = new MediatorFalso
            {
                Avisos = [Dto(Tce, "Logística Delta Sur", Contrato(Guid.NewGuid(), "Planta Norte", new DateOnly(2026, 12, 1), null))],
            };
            Services.AddScoped<IAvisoContratoTenantTec>(_ => Adaptador(mediador));
            var cut = Render<AvisoContratoNuevoAlInicio>();

            var lectura = Services.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>()["McConfirmarLectura"].Value;
            cut.Find("[role=dialog]").TextContent.Should().Contain("Logística Delta Sur");
            cut.Find("[role=dialog] [role=note]").TextContent.Should().Contain(lectura)
                .And.Contain(condicion).And.Contain(generales).And.Contain(trabajadores).And.Contain(limites);
            mediador.Enviados.Should().BeEmpty();
            await Boton(cut, aplazar).ClickAsync(new MouseEventArgs());
            mediador.Enviados.Should().BeEmpty();
            cut.FindAll("[role=dialog]").Should().BeEmpty();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task Si_cambia_el_contrato_aunque_se_vea_igual_se_exige_otro_clic_sobre_la_nueva_lectura()
    {
        var contrato = Contrato(Guid.NewGuid(), "Planta Norte", new DateOnly(2026, 12, 1), null);
        var mediador = new MediatorFalso { Avisos = [Dto(Tce, "Logística Delta Sur", contrato)] };
        Services.AddScoped<IAvisoContratoTenantTec>(_ => Adaptador(mediador));
        var cut = Render<AvisoContratoNuevoAlInicio>();
        mediador.Avisos = [Dto(Tce, "Logística Delta Sur", contrato with { ContratoAccesoId = Guid.NewGuid() })];

        await Boton(cut, "Confirmar").ClickAsync(new MouseEventArgs());

        mediador.Enviados.Should().BeEmpty();
        cut.Find("[role=alert]").TextContent.Should().Contain("Los contratos han cambiado");
        await Boton(cut, "Confirmar").ClickAsync(new MouseEventArgs());
        SoloConfirmaLoVisto(mediador, mediador.Avisos.Single());
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Otra_cuenta_u_otro_Tenant_TEC_con_identicos_contratos_no_hereda_el_clic(bool otraCuenta)
    {
        var dto = Dto(Tce, "Logística Delta Sur", Contrato(Guid.NewGuid(), "Planta Norte", new DateOnly(2026, 12, 1), null));
        var mediador = new MediatorFalso { Avisos = [dto] };
        Services.AddScoped<IAvisoContratoTenantTec>(_ => Adaptador(mediador));
        var cut = Render<AvisoContratoNuevoAlInicio>();
        mediador.Avisos = [otraCuenta ? dto with { UsuarioId = Guid.NewGuid() } : dto with { TenantTecId = Guid.NewGuid() }];

        await Boton(cut, "Confirmar").ClickAsync(new MouseEventArgs());

        mediador.Enviados.Should().BeEmpty();
        cut.FindAll("[role=dialog], [data-pieza=banda]").Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_consulta_ya_no_autoriza_el_aviso_se_retira_sin_enviar_el_comando()
    {
        var mediador = new MediatorFalso
        {
            Avisos = [Dto(Tce, "Logística Delta Sur", Contrato(Guid.NewGuid(), "Planta Norte", new DateOnly(2026, 12, 1), null))],
        };
        Services.AddScoped<IAvisoContratoTenantTec>(_ => Adaptador(mediador));
        var cut = Render<AvisoContratoNuevoAlInicio>();
        mediador.Lectura = Result.Fallo<IReadOnlyList<AvisoContratoNuevoDto>>(Error.Crear("SinCapacidad", "no"));

        await Boton(cut, "Confirmar").ClickAsync(new MouseEventArgs());

        mediador.Enviados.Should().BeEmpty();
        cut.FindAll("[role=dialog], [data-pieza=banda]").Should().BeEmpty();
    }

    private static Task<AuthenticationState> Cuenta() => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(
        new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "cookie"))));

    [Fact]
    public async Task Al_llegar_el_turno_del_aviso_lee_los_contratos_vigentes_tras_la_ventana_anterior()
    {
        var avisos = new AvisosEnCola(Aviso(Tce, "Razón anterior"));
        Services.AddScoped<IAvisoContratoTenantTec>(_ => avisos);
        var ventanas = Services.GetRequiredService<CaeManager.Web.Features.Cumplimiento.VentanasObligatorias>();
        ventanas.Marcar(this, abierta: true, obligatoria: false);
        var cut = Render<AvisoContratoNuevoAlInicio>();
        cut.FindAll("[role=dialog]").Should().BeEmpty();

        avisos.Lectura = Task.FromResult<IReadOnlyList<AvisoContratoTec>>([Aviso(OtroTce, "Razón actual")]);
        await cut.InvokeAsync(() => ventanas.Marcar(this, abierta: false));

        cut.Find("[role=dialog]").TextContent.Should().Contain("Razón actual").And.NotContain("Razón anterior");
        avisos.Llamadas.Should().BeEmpty();
    }

    [Fact]
    public async Task La_lectura_inicial_tardia_de_otra_cuenta_no_repone_el_aviso_ni_la_banda()
    {
        var lenta = new TaskCompletionSource<IReadOnlyList<AvisoContratoTec>>();
        var avisos = new AvisosEnCola { Lectura = lenta.Task };
        Services.AddScoped<IAvisoContratoTenantTec>(_ => avisos);
        var marco = Render<CascadingValue<Task<AuthenticationState>>>(p => p
            .Add(c => c.Value, Cuenta()).AddChildContent<AvisoContratoNuevoAlInicio>(_ => { }));
        var inicio = marco.FindComponent<AvisoContratoNuevoAlInicio>();
        avisos.Lectura = Task.FromResult<IReadOnlyList<AvisoContratoTec>>([Aviso(Tce, "Razón actual")]);
        marco.Render(p => p.Add(c => c.Value, Cuenta()).AddChildContent<AvisoContratoNuevoAlInicio>(_ => { }));
        inicio.Find("[role=dialog]").TextContent.Should().Contain("Razón actual");

        var antes = inicio.RenderCount;
        await inicio.InvokeAsync(() => lenta.SetResult([Aviso(Tce, "Razón anterior"), Aviso(OtroTce, "Solo activos") with { TienePendientes = false }]));
        inicio.WaitForAssertion(() => inicio.RenderCount.Should().BeGreaterThan(antes));
        inicio.Find("[role=dialog]").TextContent.Should().Contain("Razón actual").And.NotContain("Razón anterior");
        inicio.FindAll("[data-pieza=banda]").Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Otra_cuenta_con_el_mismo_TCE_no_hereda_la_banda_ni_el_clic_ni_el_cierre_anterior(bool comandoEnCurso)
    {
        var anterior = Aviso(Tce, "Razón anterior");
        var avisos = new AvisosEnCola(anterior, Aviso(OtroTce, "Solo activos") with { TienePendientes = false });
        Services.AddScoped<IAvisoContratoTenantTec>(_ => avisos);
        var marco = Render<CascadingValue<Task<AuthenticationState>>>(p => p
            .Add(c => c.Value, Cuenta()).AddChildContent<AvisoContratoNuevoAlInicio>(_ => { }));
        marco.Find("[data-pieza=banda]").TextContent.Should().Contain("Solo activos");
        var lectura = new TaskCompletionSource<IReadOnlyList<AvisoContratoTec>>();
        var comando = new TaskCompletionSource<ResultadoAccionTec>();
        if (comandoEnCurso)
            avisos.Confirmacion = comando.Task;
        else
            avisos.Lectura = lectura.Task;

        var clic = Boton(marco, "Confirmar").ClickAsync(new MouseEventArgs());
        marco.WaitForAssertion(() => avisos.Lecturas.Should().Be(2));
        if (comandoEnCurso)
            marco.WaitForAssertion(() => avisos.Llamadas.Should().ContainSingle());
        avisos.Lectura = Task.FromResult<IReadOnlyList<AvisoContratoTec>>([Aviso(Tce, "Razón actual")]);
        marco.Render(p => p.Add(c => c.Value, Cuenta()).AddChildContent<AvisoContratoNuevoAlInicio>(_ => { }));
        marco.FindAll("[data-pieza=banda]").Should().BeEmpty();
        marco.Find("[role=dialog]").TextContent.Should().Contain("Razón actual").And.NotContain("Razón anterior");

        lectura.SetResult([anterior]);
        comando.SetResult(ResultadoAccionTec.Hecho);
        await clic;

        avisos.Llamadas.Should().HaveCount(comandoEnCurso ? 1 : 0);
        marco.Find("[role=dialog]").TextContent.Should().Contain("Razón actual").And.NotContain("Razón anterior");
    }

    [Fact]
    public async Task Retirar_la_seleccion_mientras_se_comprueban_los_contratos_descarta_la_lectura_y_el_clic()
    {
        var seleccion = new Seleccion();
        Services.AddSingleton<ITenantActual>(seleccion);
        var visto = Aviso(Tce, "Logística Delta Sur");
        var avisos = new AvisosEnCola(visto, Aviso(OtroTce, "Solo activos") with { TienePendientes = false });
        Services.AddScoped<IAvisoContratoTenantTec>(_ => avisos);
        var cut = Render<AvisoContratoNuevoAlInicio>();
        var lectura = new TaskCompletionSource<IReadOnlyList<AvisoContratoTec>>();
        avisos.Lectura = lectura.Task;

        var clic = Boton(cut, "Confirmar").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => avisos.Lecturas.Should().Be(2));
        await cut.InvokeAsync(seleccion.Retirar);
        lectura.SetResult([visto]);
        await clic;

        cut.FindAll("[role=dialog], [data-pieza=banda]").Should().BeEmpty();
        avisos.Llamadas.Should().BeEmpty();
    }

    private sealed class Seleccion : ITenantActual, IAvisoSeleccionRetirada
    {
        public Guid? TenantId { get; private set; } = Guid.NewGuid();
        public event Action<Guid>? TenantSeleccionadoRetirado;
        public void Retirar()
        {
            var anterior = TenantId!.Value;
            TenantId = Guid.NewGuid();
            TenantSeleccionadoRetirado?.Invoke(anterior);
        }
    }

    [Theory]
    [InlineData("es-ES", "Puedes confirmar al Cliente sin nombre disponible en")]
    [InlineData("ca-ES", "Pots confirmar el Client sense nom disponible a")]
    public void La_banda_de_contratos_activos_no_repite_el_rotulo_si_falta_el_nombre(string idioma, string frase)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(idioma);
            var mediador = new MediatorFalso
            {
                Avisos = [Dto(Tce, null, Contrato(Guid.NewGuid(), "Planta Norte", new DateOnly(2026, 12, 1), null, pendiente: false))],
            };
            Services.AddScoped<IAvisoContratoTenantTec>(_ => Adaptador(mediador));

            var cut = Render<AvisoContratoNuevoAlInicio>();

            cut.Find("[data-pieza=banda]").TextContent.Should().Contain(frase);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task El_par_con_solo_activos_se_queda_en_la_pagina_al_confirmar_el_par_con_pendientes()
    {
        var inicio = new DateOnly(2026, 12, 1);
        var mediador = new MediatorFalso
        {
            Avisos =
            [
                Dto(Tce, "Logística Delta Sur", Contrato(Guid.NewGuid(), "Planta Norte", inicio, null, pendiente: false)),
                Dto(OtroTce, "Frío Industrial", Contrato(Guid.NewGuid(), "Almacén Sur", inicio, null)),
            ],
        };
        Services.AddScoped<IAvisoContratoTenantTec>(_ => Adaptador(mediador));

        var cut = Render<AvisoContratoNuevoAlInicio>();

        cut.Find("[role=dialog]").TextContent.Should().Contain("Frío Industrial").And.NotContain("Logística Delta Sur");
        cut.Find("[data-pieza=banda]").TextContent.Should().Contain("Logística Delta Sur").And.NotContain("Frío Industrial");
        await Boton(cut, "Confirmar").ClickAsync(new MouseEventArgs());

        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.FindAll("[data-pieza=banda]").Should().ContainSingle().Which.TextContent.Should().Contain("Logística Delta Sur");
        SoloConfirmaLoVisto(mediador, mediador.Avisos[1]);
    }

    [Fact]
    public async Task Al_entrar_se_confirma_aviso_a_aviso_y_Mas_tarde_los_deja_para_la_proxima_vez()
    {
        var avisos = new AvisosEnCola(Aviso(Tce, "Logística Delta Sur S.A."), Aviso(OtroTce, "Frío Industrial Cierzo S.L."));
        Services.AddScoped<IAvisoContratoTenantTec>(_ => avisos);
        var cut = Render<AvisoContratoNuevoAlInicio>();

        cut.Find("[role=dialog]").TextContent.Should().Contain("Logística Delta Sur S.A.");
        await Boton(cut, "Confirmar").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should().Contain("Frío Industrial Cierzo S.L."));
        await Boton(cut, "Más tarde").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().BeEmpty());
        avisos.Llamadas.Should().Equal($"confirmar:{Tce}");
    }

    [Fact]
    public async Task Al_entrar_un_aviso_que_no_se_pudo_registrar_se_queda_abierto_con_el_error()
    {
        var avisos = new AvisosEnCola(Aviso(Tce, "Logística Delta Sur S.A.")) { Respuesta = ResultadoAccionTec.Error };
        Services.AddScoped<IAvisoContratoTenantTec>(_ => avisos);
        var cut = Render<AvisoContratoNuevoAlInicio>();

        await Boton(cut, "Confirmar").ClickAsync(new MouseEventArgs());

        cut.Find("[role=dialog]").TextContent.Should().Contain("No se ha podido registrar tu respuesta.");
        avisos.Llamadas.Should().Equal($"confirmar:{Tce}");
    }

    [Fact]
    public void Al_entrar_sin_avisos_o_si_la_lectura_falla_no_se_pinta_nada()
    {
        Services.AddScoped<IAvisoContratoTenantTec>(_ => new AvisosEnCola { Falla = true });

        Render<AvisoContratoNuevoAlInicio>().FindAll("[role=dialog]").Should().BeEmpty();
    }

    private static AvisoContratoTec Aviso(Guid id, string cliente) =>
        new(id, cliente, "XX", null, null, 1, null, "Desde el 01/12/2026", null, null, [], null, null, TienePendientes: true);

    private static List<string> Botones(IElement dialogo) =>
        dialogo.QuerySelectorAll("button").Select(b => b.TextContent.Trim()).ToList();

    private static IElement Boton(IRenderedComponent<IComponent> cut, string texto) =>
        cut.Find("[role=dialog]").QuerySelectorAll("button").First(b => b.TextContent.Trim() == texto);

    private sealed class AvisosEnCola(params AvisoContratoTec[] avisos) : IAvisoContratoTenantTec
    {
        public bool Disponible => true;
        public bool Falla { get; init; }
        public ResultadoAccionTec Respuesta { get; init; } = ResultadoAccionTec.Hecho;
        public List<string> Llamadas { get; } = [];
        public Task<IReadOnlyList<AvisoContratoTec>>? Lectura { get; set; }
        public Task<ResultadoAccionTec>? Confirmacion { get; set; }
        public int Lecturas { get; private set; }

        public Task<IReadOnlyList<AvisoContratoTec>> PendientesAsync(CancellationToken ct = default)
        {
            Lecturas++;
            if (Falla) throw new InvalidOperationException("lectura caída (simulada)");
            return Lectura ?? Task.FromResult<IReadOnlyList<AvisoContratoTec>>(avisos);
        }

        public Task<ResultadoAccionTec> ConfirmarAsync(AvisoContratoTec aviso, CancellationToken ct = default)
        {
            Llamadas.Add($"confirmar:{aviso.ClienteEmpresarialId}");
            return Confirmacion ?? Task.FromResult(Respuesta);
        }
    }

    private sealed class MediatorFalso : IMediator
    {
        public IReadOnlyList<AvisoContratoNuevoDto> Avisos { get; set; } = [];
        public Result<IReadOnlyList<AvisoContratoNuevoDto>>? Lectura { get; set; }
        public Result<DecisionTenantTceDto> Resultado { get; init; } =
            Result.Exito(new DecisionTenantTceDto(EstadoConfirmacionTenantTce.Confirmado, 0));
        public List<object> Enviados { get; } = [];
        public int Lecturas { get; private set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is ObtenerAvisosContratoNuevoQuery)
            {
                Lecturas++;
                return Task.FromResult((TResponse)(object)(Lectura ?? Result.Exito(Avisos)));
            }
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
