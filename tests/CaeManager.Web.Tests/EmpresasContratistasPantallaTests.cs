using Bunit;
using Microsoft.AspNetCore.Components.Web;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DarDeAltaEmpresaContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Web.Features.Inbound.EmpresaContratista.Components;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ListadoEmpresasContratistas;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using CaeManager.Web.Features.Inbound.EmpresaContratista.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>Listado de Empresas contratistas del Cliente empresarial: estado documental, filtros y estados vacíos.</summary>
public class EmpresasContratistasPantallaTests : BunitContext
{
    private static readonly Guid ConContrato = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly Guid SinContrato = Guid.Parse("cccccccc-0000-0000-0000-000000000002");

    // La participación de ConContrato en el contrato; por defecto, dentro desde 2020.
    private ParticipacionContratoAccesoDto _participacion =
        new(Guid.NewGuid(), ConContrato, EstadoParticipacionContrato.Activa, new DateOnly(2020, 1, 1), null);

    private EstadoContratoAcceso _estadoContrato = EstadoContratoAcceso.Activo;
    private bool _vencidoSinCierre;
    private DateOnly _inicioContrato = new(2020, 1, 1);

    private readonly List<DarDeAltaEmpresaContratistaCommand> _altas = [];

    private bool _listadoFalla;

    private sealed class Mediador(IReadOnlyList<EmpresaContratistaListadoDto> empresas, bool vinculado, InformeCumplimientoInboundDto? informe, bool vigente, bool principal, string? centro, ParticipacionContratoAccesoDto participacion, EstadoContratoAcceso estado, DateOnly inicio, bool vencidoSinCierre, List<DarDeAltaEmpresaContratistaCommand> altas, Func<bool> listadoFalla) : IMediator
    {
        private object Anotar(DarDeAltaEmpresaContratistaCommand alta)
        {
            altas.Add(alta);
            return Result.Exito(new EmpresaContratistaDadaDeAlta(Guid.NewGuid(), alta.RazonSocial, alta.Cif, Reutilizada: false));
        }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            return (TResponse)(request switch
            {
                ObtenerListadoEmpresasContratistasQuery when listadoFalla() => throw new InvalidOperationException("sin lectura"),
                ObtenerListadoEmpresasContratistasQuery => (object)empresas,
                ObtenerContratosAccesoQuery => (IReadOnlyList<ContratoAccesoDto>)
                [
                    new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), principal ? ConContrato : Guid.NewGuid(), inicio, new DateOnly(2099, 12, 31),
                        null, true, vigente, null, Guid.NewGuid(), estado, TipoContratoAcceso.Recurrente,
                        PropiaActividadContrato.Si, 1, 10, null, null,
                        [participacion], vinculado) { VencidoSinCierre = vencidoSinCierre },
                ],
                ObtenerDatosDeFilasContratoAccesoQuery q => q.ContratoIds.Select(id => new DatosFilaContratoAccesoDto(
                    id, "Montajes Moncayo S.L.", "B12345674", centro, "Logística Delta Sur S.A.")).ToList(),
                // Quien no valida no recibe informe: la fila no puede presumir ningún estado.
                ObtenerInformeCumplimientoInboundQuery => informe!,
                DarDeAltaEmpresaContratistaCommand alta => Anotar(alta),
                _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}."),
            });
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }

    private IRenderedComponent<EmpresasContratistas> Pintar(params EmpresaContratistaListadoDto[] empresas) =>
        Pintar(vinculado: true, informe: null, empresas);

    private IRenderedComponent<EmpresasContratistas> Pintar(
        bool vinculado, InformeCumplimientoInboundDto? informe, params EmpresaContratistaListadoDto[] empresas) =>
        Pintar(vinculado, informe, vigente: true, principal: true, "Planta Zaragoza Norte", empresas);

    private IRenderedComponent<EmpresasContratistas> Pintar(
        bool vinculado, InformeCumplimientoInboundDto? informe, bool vigente, bool principal, string? centro,
        params EmpresaContratistaListadoDto[] empresas)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura();
        Services.AddScoped<IMediator>(_ => new Mediador(empresas, vinculado, informe, vigente, principal, centro, _participacion, _estadoContrato, _inicioContrato, _vencidoSinCierre, _altas, () => _listadoFalla));
        Services.AddScoped<ResolutorContratosAcceso>();
        Services.AddScoped<CaeManager.Web.Components.DesignSystem.ToastService>();
        Services.AddScoped<CaeManager.Application.Common.ITenantActual>(_ => new SeleccionEmpresaGestionadaDePrueba());
        var cut = Render<EmpresasContratistas>();
        cut.WaitForState(() => !cut.Markup.Contains("aria-busy=\"true\""), TimeSpan.FromSeconds(5));
        return cut;
    }

    private static EmpresaContratistaListadoDto Empresa(Guid id, string nombre) => new(id, nombre, "B12345674", "43.21", "No tiene SPA");

    [Fact]
    public void Sin_informe_la_Empresa_con_contrato_no_se_da_por_al_dia()
    {
        var cut = Pintar(Empresa(ConContrato, "Montajes Moncayo S.L."), Empresa(SinContrato, "Pinturas Ebro S.L."));

        cut.WaitForAssertion(() => cut.FindAll("tr[data-empresa]").Should().HaveCount(2));
        var conContrato = cut.Find($"tr[data-empresa='{ConContrato}']");
        conContrato.TextContent.Should().Contain("Planta Zaragoza Norte").And.Contain("—");
        conContrato.QuerySelector("[data-cumplimiento]")!.TextContent.Should().Contain("Falta el recuento de requisitos").And.NotContain("%");
        conContrato.QuerySelector(".col-estado")!.TextContent.Trim().Should().Be("—");
        cut.Find($"tr[data-empresa='{SinContrato}']").QuerySelector(".col-estado")!.TextContent.Should().Contain("Sin contratos en vigor");
    }

    [Theory]
    [InlineData(true, 0, "Al día", "3")]
    [InlineData(false, 0, "—", "—")]
    [InlineData(false, 1, "Pendiente", "—")]
    public void Con_contratos_sin_cubrir_por_el_informe_no_hay_cifras_ni_Al_dia(
        bool vinculado, int noAlDia, string estado, string trabajadores)
    {
        var informe = InformeCumplimientoInboundDto.Vacio with
        {
            TotalesPorEmpresaContratista =
            [
                new CumplimientoEmpresaContratistaDto(ConContrato, "Montajes Moncayo S.L.", new RecuentoCumplimientoInbound(2, noAlDia, 0, 0))
                {
                    TrabajadoresConfirmados = 3,
                    ParticipacionesValoradas = [_participacion.Id],
                },
            ],
        };

        var cut = Pintar(vinculado, informe, Empresa(ConContrato, "Montajes Moncayo S.L."));

        cut.WaitForAssertion(() => cut.FindAll("tr[data-empresa]").Should().HaveCount(1));
        cut.Find("td.col-estado").TextContent.Should().Contain(estado);
        cut.Find("[data-trabajadores]").TextContent.Trim().Should().Be(trabajadores);
        if (!vinculado)
            cut.Find("[data-cumplimiento]").TextContent.Should().Contain($"2 requisitos al día y {noAlDia} pendientes").And.NotContain("%");
    }

    [Theory]
    [InlineData(0, 0, "0 requisitos exigibles", "—")]
    [InlineData(0, 3, "0 %", "Pendiente")]
    [InlineData(2, 1, "67 %", "Pendiente")]
    [InlineData(999, 1, "999 de 1000 requisitos al día", "Pendiente")]
    [InlineData(2, 0, "100 %", "Al día")]
    public void La_fila_cuenta_lo_exigido_a_Empresa_y_Trabajador_sin_dar_un_cien_por_cien_por_redondeo(
        int alDia, int pendientes, string detalle, string estado)
    {
        var informe = InformeCumplimientoInboundDto.Vacio with
        {
            TotalesPorEmpresaContratista =
            [
                new CumplimientoEmpresaContratistaDto(ConContrato, "Montajes", new RecuentoCumplimientoInbound(alDia, 0, 0, pendientes))
                {
                    ParticipacionesValoradas = [_participacion.Id],
                },
            ],
        };
        var cut = Pintar(true, informe, Empresa(ConContrato, "Montajes"));
        cut.WaitForAssertion(() => cut.Find("[data-cumplimiento]").TextContent.Should().Contain(detalle));
        cut.Find("td.col-estado").TextContent.Should().Contain(estado);
        if (!detalle.Contains('%')) cut.Find("[data-cumplimiento]").TextContent.Should().NotContain("%");
    }

    [Fact]
    public void El_informe_de_otra_Participacion_con_igual_recuento_no_completa_el_listado()
    {
        var informe = InformeCumplimientoInboundDto.Vacio with
        {
            TotalesPorEmpresaContratista =
            [
                new CumplimientoEmpresaContratistaDto(ConContrato, "Montajes", new RecuentoCumplimientoInbound(2, 0, 0, 0))
                {
                    ParticipacionesValoradas = [Guid.NewGuid()],
                    TrabajadoresConfirmados = 3,
                },
            ],
        };
        var cut = Pintar(true, informe, Empresa(ConContrato, "Montajes"));
        cut.WaitForAssertion(() => cut.Find("[data-cumplimiento]").TextContent.Should().Contain("Falta el recuento").And.NotContain("%"));
        cut.Find("td.col-estado").TextContent.Trim().Should().Be("—");
        cut.Find("[data-trabajadores]").TextContent.Trim().Should().Be("—");
    }

    [Theory]
    [InlineData(false, true, true, "Sin contratos en vigor")]
    [InlineData(true, false, true, "—")]
    [InlineData(true, true, false, "—")]
    public void Un_contrato_que_no_esta_en_vigor_o_que_el_informe_no_cuenta_no_da_Al_dia(
        bool vigente, bool principal, bool centroVisible, string estado)
    {
        var informe = InformeCumplimientoInboundDto.Vacio with
        {
            TotalesPorEmpresaContratista =
                [new CumplimientoEmpresaContratistaDto(ConContrato, "Montajes Moncayo S.L.", new RecuentoCumplimientoInbound(2, 0, 0, 0))
                {
                    ParticipacionesValoradas = [_participacion.Id],
                }],
        };

        var cut = Pintar(vinculado: true, informe, vigente, principal, centroVisible ? "Planta Zaragoza Norte" : null,
            Empresa(ConContrato, "Montajes Moncayo S.L."));

        cut.WaitForAssertion(() => cut.FindAll("tr[data-empresa]").Should().HaveCount(1));
        cut.Find("td.col-estado").TextContent.Should().Contain(estado);
    }

    [Fact]
    public void Una_Empresa_sin_datos_legibles_sale_como_no_disponible()
    {
        var cut = Pintar(new EmpresaContratistaListadoDto(ConContrato, null, null, null, null));

        cut.WaitForAssertion(() => cut.Find("tr[data-empresa]").TextContent.Should().Contain("Empresa no disponible"));
    }

    // La lista cambia entre la primera carga y la recarga: el aviso sale de lo que hay después del alta.
    [Theory]
    [InlineData(false, "Pinturas Ebro S.L. dada de alta, pero todavía no sale en tu lista: el alta por sí sola no basta para ver sus datos.")]
    [InlineData(true, "Pinturas Ebro S.L. dada de alta.")]
    public async Task Tras_el_alta_el_aviso_dice_si_la_Empresa_aun_no_sale_en_la_lista(bool enLista, string aviso)
    {
        var nueva = Empresa(SinContrato, "Pinturas Ebro S.L.");
        var otra = Empresa(ConContrato, "Montajes Moncayo S.L.");
        EmpresaContratistaListadoDto[] filas = [enLista ? otra : nueva];
        var cut = Pintar(filas);
        await cut.FindAll("button").First(b => b.TextContent.Contains("Dar de alta Empresa contratista")).ClickAsync(new MouseEventArgs());
        var alta = cut.FindComponent<AltaEmpresaContratistaDrawer>();
        filas[0] = enLista ? nueva : otra;

        await cut.InvokeAsync(() => alta.Instance.OnDadaDeAlta.InvokeAsync(
            new EmpresaContratistaDadaDeAlta(SinContrato, "Pinturas Ebro S.L.", "B12345674", Reutilizada: false)));

        var toasts = Services.GetRequiredService<CaeManager.Web.Components.DesignSystem.ToastService>();
        cut.WaitForAssertion(() => toasts.Mensajes.Select(m => m.Mensaje).Should().Equal(aviso));
        cut.FindAll("[data-pieza=ficha-empresa-contratista]").Should().HaveCount(enLista ? 1 : 0);
    }

    [Fact]
    public async Task Si_la_recarga_tras_el_alta_falla_el_aviso_no_afirma_que_la_Empresa_no_sale_en_la_lista()
    {
        var cut = Pintar(Empresa(ConContrato, "Montajes Moncayo S.L."));
        await cut.FindAll("button").First(b => b.TextContent.Contains("Dar de alta Empresa contratista")).ClickAsync(new MouseEventArgs());
        var alta = cut.FindComponent<AltaEmpresaContratistaDrawer>();
        _listadoFalla = true;

        await cut.InvokeAsync(() => alta.Instance.OnDadaDeAlta.InvokeAsync(
            new EmpresaContratistaDadaDeAlta(SinContrato, "Pinturas Ebro S.L.", "B12345674", Reutilizada: false)));

        var toasts = Services.GetRequiredService<CaeManager.Web.Components.DesignSystem.ToastService>();
        cut.WaitForAssertion(() => toasts.Mensajes.Select(m => m.Mensaje).Should().Equal("Pinturas Ebro S.L. dada de alta."));
    }

    [Fact]
    public async Task El_alta_envia_el_CIF_sin_guiones_ni_espacios()
    {
        var cut = Pintar();
        await cut.FindAll("button").First(b => b.TextContent.Contains("Dar de alta Empresa contratista")).ClickAsync(new MouseEventArgs());
        var alta = cut.FindComponent<AltaEmpresaContratistaDrawer>();

        await cut.InvokeAsync(() => alta.FindComponents<CampoTexto>()[0].Instance.ValorChanged.InvokeAsync(" b-10380186 "));
        await cut.InvokeAsync(() => alta.FindComponents<CampoTexto>()[1].Instance.ValorChanged.InvokeAsync("Andamios Aragón S.L."));
        await cut.InvokeAsync(() => alta.FindComponents<CampoSelectAvanzado>()[0].Instance.ValorChanged.InvokeAsync("43.21"));
        await cut.InvokeAsync(() => alta.FindComponents<CampoSelectAvanzado>()[1].Instance.ValorChanged.InvokeAsync(
            DarDeAltaEmpresaContratistaCommand.SinSpa));
        await cut.Find("[role=dialog]").QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Dar de alta Empresa contratista")
            .ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => _altas.Should().ContainSingle().Which.Cif.Should().Be("B10380186"));
    }

    [Fact]
    public async Task El_alta_exige_actividad_y_SPA()
    {
        var cut = Pintar();

        await cut.FindAll("button").First(b => b.TextContent.Contains("Dar de alta Empresa contratista")).ClickAsync(new MouseEventArgs());
        await cut.Find("[role=dialog]").QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Dar de alta Empresa contratista")
            .ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=alta-empresa-actividad] .campo-mensaje-error").Should().NotBeNull());
        cut.Find("[data-pieza=alta-empresa-spa] .campo-mensaje-error").Should().NotBeNull();
    }

    [Fact]
    public async Task El_nombre_abre_la_ficha_con_sus_contratos_de_acceso()
    {
        var cut = Pintar(Empresa(ConContrato, "Montajes Moncayo S.L."));
        cut.WaitForAssertion(() => cut.FindAll("tr[data-empresa]").Should().HaveCount(1));
        cut.Find("tr[data-empresa]").TextContent.Should().Contain("1 contrato");

        await cut.Find("tr[data-empresa] button.nombre-abre-vista-rapida").ClickAsync(new MouseEventArgs());

        var ficha = cut.Find("[role=dialog]");
        ficha.QuerySelector("[data-pieza=ficha-empresa-contratista]")!.TextContent.Should().Contain("B12345674").And.Contain("No tiene SPA");
        ficha.QuerySelector("[data-pieza=fila]")!.TextContent.Should()
            .Contain("Planta Zaragoza Norte").And.Contain("Del 01/01/2020 al 31/12/2099").And.Contain("Activo");
        ficha.TextContent.Should().NotContain("Solo consulta");
    }

    [Theory]
    [InlineData(EstadoParticipacionContrato.Retirada, 2020, "Retirada")]
    [InlineData(EstadoParticipacionContrato.Anulada, 2020, "Anulada")]
    [InlineData(EstadoParticipacionContrato.Activa, 2098, "Futura")]
    public async Task La_ficha_no_presenta_como_activo_un_contrato_en_el_que_la_Empresa_no_esta(
        EstadoParticipacionContrato estado, int alta, string etiqueta)
    {
        using var reloj = RelojDePrueba.FijarDia();
        _participacion = _participacion with { Estado = estado, FechaAlta = new DateOnly(alta, 1, 1) };
        var cut = Pintar(Empresa(ConContrato, "Montajes Moncayo S.L."));
        cut.WaitForAssertion(() => cut.FindAll("tr[data-empresa]").Should().HaveCount(1));

        await cut.Find("tr[data-empresa] button.nombre-abre-vista-rapida").ClickAsync(new MouseEventArgs());

        cut.Find("[role=dialog] [data-pieza=fila]").TextContent.Should().Contain(etiqueta).And.NotContain("Activo");
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar, 2098, 2098, "Pendiente de confirmar")]
    [InlineData(EstadoContratoAcceso.Rechazado, 2098, 2098, "Rechazado")]
    [InlineData(EstadoContratoAcceso.Cancelado, 2098, 2098, "Cancelado")]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar, 2020, 2098, "Pendiente de confirmar")]
    [InlineData(EstadoContratoAcceso.Activo, 2098, 2098, "Activo")]
    public async Task La_ficha_dice_el_estado_del_contrato_aunque_la_participacion_aun_no_haya_empezado(
        EstadoContratoAcceso estado, int inicio, int alta, string etiqueta)
    {
        using var reloj = RelojDePrueba.FijarDia();
        _estadoContrato = estado;
        _inicioContrato = new DateOnly(inicio, 1, 1);
        _participacion = _participacion with { FechaAlta = new DateOnly(alta, 1, 1) };
        var cut = Pintar(Empresa(ConContrato, "Montajes Moncayo S.L."));
        cut.WaitForAssertion(() => cut.FindAll("tr[data-empresa]").Should().HaveCount(1));

        await cut.Find("tr[data-empresa] button.nombre-abre-vista-rapida").ClickAsync(new MouseEventArgs());

        cut.Find("[role=dialog] [data-pieza=fila]").TextContent.Should().Contain(etiqueta).And.NotContain("Futura");
    }

    [Theory]
    [InlineData(true, "Activo · Fin superado sin cerrar", "badge-advertencia")]
    [InlineData(false, "Activo", "badge-exito")]
    public async Task La_ficha_avisa_de_un_contrato_abierto_con_el_fin_ya_pasado(bool vencido, string etiqueta, string tono)
    {
        _vencidoSinCierre = vencido;
        var cut = Pintar(Empresa(ConContrato, "Montajes Moncayo S.L."));
        cut.WaitForAssertion(() => cut.FindAll("tr[data-empresa]").Should().HaveCount(1));

        await cut.Find("tr[data-empresa] button.nombre-abre-vista-rapida").ClickAsync(new MouseEventArgs());

        var estado = cut.Find("[role=dialog] [data-pieza=fila] .badge");
        estado.TextContent.Trim().Should().Be(etiqueta);
        estado.ClassList.Should().Contain(tono);
    }

    [Fact]
    public void Sin_contratos_en_vigor_la_celda_dice_Ninguno_con_su_rotulo_para_movil()
    {
        var cut = Pintar(Empresa(SinContrato, "Pinturas Ebro S.L."));
        cut.WaitForAssertion(() => cut.FindAll("tr[data-empresa]").Should().HaveCount(1));

        var celda = cut.Find("tr[data-empresa] td[data-rotulo='Contratos en vigor']");
        celda.TextContent.Trim().Should().Be("Ninguno");
    }
    // En móvil la fila se recoloca como ficha (ListasInboundEnMovilCssTests): el CSS se apoya en estas clases y rótulos.
    [Fact]
    public async Task La_fila_marca_la_celda_del_boton_de_ficha_y_rotula_las_cifras_sin_cabecera()
    {
        var cut = Pintar(Empresa(ConContrato, "Montajes Moncayo S.L."));
        cut.WaitForAssertion(() => cut.FindAll("tr[data-empresa]").Should().HaveCount(1));

        cut.Find("table").ClassList.Should().Contain("ec-tabla");
        cut.FindAll("tr[data-empresa] td[data-rotulo]").Select(td => td.GetAttribute("data-rotulo"))
            .Should().Equal("Trabajadores", "Cumplimiento", "Estado documental");
        await cut.Find("tr[data-empresa] td.ec-ficha button").ClickAsync(new MouseEventArgs());
        cut.Find("[role=dialog] [data-pieza=ficha-empresa-contratista]").Should().NotBeNull();
    }

    [Fact]
    public void Buscar_dentro_del_filtro_de_Centro_solo_acota_las_Empresas_al_elegirlo()
    {
        var cut = Pintar(Empresa(ConContrato, "Montajes Moncayo S.L."), Empresa(SinContrato, "Pinturas Ebro S.L."));
        cut.WaitForElement(".pfb-disparador").Click();
        cut.Find(".franja-estado-boton").TextContent.Trim().Should().StartWith("Todas");
        cut.Find(".pfb-opcion").TextContent.Trim().Should().Be("Todos");
        cut.Find(".pfb-buscar").GetAttribute("aria-label").Should().Be("Buscar en Centro");
        cut.Find(".pfb-buscar").Input("zzz");
        cut.FindAll(".pfb-opcion").Should().BeEmpty();
        cut.Find(".pfb-vacio").TextContent.Should().Contain("Ninguna opción coincide");
        cut.FindAll("tr[data-empresa]").Should().HaveCount(2);

        cut.Find(".pfb-buscar").Input("zaragoza");
        cut.FindAll(".pfb-opcion").Should().ContainSingle().Which.TextContent.Should().Be("Planta Zaragoza Norte");
        cut.Find(".pfb-opcion").Click();
        cut.FindAll("tr[data-empresa]").Should().ContainSingle().Which.GetAttribute("data-empresa").Should().Be(ConContrato.ToString());
        cut.Find(".pfb-disparador").Click();
        cut.FindAll(".pfb-opcion").First().Click();
        cut.FindAll("tr[data-empresa]").Should().HaveCount(2);
    }

    [Fact]
    public void Sin_Empresas_no_ofrece_filtros()
    {
        var cut = Pintar();

        cut.WaitForAssertion(() => cut.FindAll(".barra-filtros-pastillas").Should().BeEmpty());
        cut.FindAll("tr[data-empresa]").Should().BeEmpty();
    }

    [Fact]
    public void Una_busqueda_sin_coincidencias_ofrece_quitar_los_filtros()
    {
        var cut = Pintar(Empresa(ConContrato, "Montajes Moncayo S.L."));
        cut.WaitForAssertion(() => cut.FindAll("tr[data-empresa]").Should().HaveCount(1));

        cut.Find("[data-filtro-pantalla]").Input("zzz");

        cut.WaitForAssertion(() => cut.FindAll("tr[data-empresa]").Should().BeEmpty());
        cut.Find(".limpiar-filtros-barra").Click();
        cut.WaitForAssertion(() => cut.FindAll("tr[data-empresa]").Should().HaveCount(1));
    }
}
