using System.Security.Claims;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Inicio;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.Dashboard.Pages;
using CaeManager.Web.Features.Inbound;
using CaeManager.Web.Features.Inbound.TenantTec.Components;
using CaeManager.Web.Services;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static CaeManager.Web.Tests.RequerimientosTenantTecConBackendTests;

namespace CaeManager.Web.Tests;

public partial class InicioGen2Tests
{
    private const string EnlacesRequerimientos = ".avisos-requerimientos a";

    private static RequerimientoTecDto PendienteDeSubir() =>
        Fila("Seguro", SujetoRequerimientoTec.Empresa, "Montajes", false);

    private static RequerimientoTecDto Validado(EstadoDocumento estado) =>
        Fila("Seguro", SujetoRequerimientoTec.Empresa, "Montajes", true,
            estadoDocumento: estado, veredicto: new VeredictoRequerimientoTecDto(
                EstadoVeredictoTec.Aceptada, null, DateTime.UtcNow, Guid.NewGuid()));

    private sealed class FiltroTec(bool esTec, Task<bool>? respuesta = null) : IEsTenantTecInbound
    {
        public int Consultas { get; private set; }

        public Task<bool> EsAsync(CancellationToken cancellationToken = default)
        {
            Consultas++;
            return respuesta ?? Task.FromResult(esTec);
        }
    }

    private const string SinDatosTodavia = "Este contexto todavía no tiene datos";

    private IRenderedComponent<Inicio> ConComprobacion(IEsTenantTecInbound filtro, int trabajadores = 1, bool interactivo = true)
    {
        var registro = InboundServicios.Registrar(new ServiceCollection())
            .Select(d => d.ImplementationInstance).OfType<ComponenteDeInicio>()
            .Single(c => c.Componente == typeof(AvisoRequerimientosAlInicio));
        Services.AddSingleton(registro);
        Services.AddLogging();
        Services.AddSingleton(filtro);
        Services.AddSingleton<ISender>(new MediadorPorFuncion(_ => Array.Empty<RequerimientoTecDto>()));
        return Renderizar(new MediadorDeInicio { Kpis = KpisACero() with { TrabajadoresActivos = trabajadores } },
            rol: Roles.Administrador, cultura: "es-ES", interactivo: interactivo);
    }

    /// <summary>La organización sin Inbound no pierde su mensaje: lo ve en cuanto se sabe que el módulo no tiene nada.</summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    public async Task Antes_de_saber_si_es_una_contratista_el_Inicio_no_afirma_que_no_hay_nada(bool esTec, int trabajadores)
    {
        var respuesta = new TaskCompletionSource<bool>();
        var cut = ConComprobacion(new FiltroTec(esTec, respuesta.Task), trabajadores);

        cut.Markup.Should().NotContain(NadaPendiente).And.NotContain(SinDatosTodavia);

        await cut.InvokeAsync(() => respuesta.SetResult(esTec));

        cut.WaitForAssertion(() =>
        {
            if (trabajadores == 0)
                cut.Markup.Should().Contain(SinDatosTodavia);
            else
                Cierre(cut).Should().Be(NadaPendiente);
        });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public void Sin_circuito_interactivo_el_Inicio_no_afirma_que_no_hay_nada(int trabajadores)
    {
        var cut = ConComprobacion(new FiltroTec(true), trabajadores, interactivo: false);

        cut.FindAll(".contenedor-pagina").Should().NotBeEmpty("control positivo: el Inicio se pintó");
        cut.Markup.Should().NotContain(NadaPendiente).And.NotContain(SinDatosTodavia);
    }

    private static EsTenantTecPorContratoVinculado ComprobacionQueFalla(Exception fallo) =>
        new(new MediadorPorFuncion(_ => throw fallo));

    [Theory]
    [InlineData(false, "No se han podido comprobar todos tus pendientes.")]
    [InlineData(true, NadaPendiente)]
    public void Si_falla_saber_si_es_una_contratista_el_Inicio_no_dice_que_no_hay_nada_pendiente(bool denegada, string cierre)
    {
        var cut = ConComprobacion(ComprobacionQueFalla(
            denegada ? new UnauthorizedAccessException() : new InvalidOperationException("Fallo")));

        cut.WaitForAssertion(() => Cierre(cut).Should().Be(cierre));
        cut.FindAll(CierrePendiente).Should().BeEmpty();
        cut.FindAll("a[href='/inbound/requerimientos']").Should().BeEmpty("no se sabe si la organización tiene contratos de acceso");
        cut.Markup.Should().NotContain("contratos de acceso");
    }

    [Fact]
    public void Si_falla_saber_si_es_una_contratista_la_organizacion_sin_datos_conserva_su_explicacion()
    {
        var cut = ConComprobacion(ComprobacionQueFalla(new InvalidOperationException("Fallo")), trabajadores: 0);

        cut.WaitForAssertion(() => cut.Markup.Should().Contain(SinDatosTodavia));
        cut.Markup.Should().NotContain("contratos de acceso");
    }

    [Theory]
    [InlineData(EstadoDocumento.SinConfirmar)]
    [InlineData(EstadoDocumento.Faltante)]
    public void Un_Validado_sin_vigencia_confirmada_se_anuncia_en_Inicio(EstadoDocumento estado)
    {
        var cut = ConRequerimientos([Validado(estado)]);

        Cierre(cut).Should().Be("Tienes 1 documento de tus contratos de acceso por gestionar.");
        cut.FindAll(EnlacesRequerimientos).Should().ContainSingle().Which.TextContent.Should().Contain("Sin vigencia");
    }

    [Fact]
    public void Dos_Trabajadores_con_el_mismo_nombre_se_distinguen_en_Inicio_por_su_documento()
    {
        var cut = ConRequerimientos(
        [
            Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Marta Ruiz", false) with { SujetoDocumento = "****678Z" },
            Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Marta Ruiz", false) with { SujetoDocumento = "****001R" },
        ]);

        cut.FindAll(EnlacesRequerimientos).Select(a => a.TextContent).Should().SatisfyRespectively(
            a => a.Should().Contain("Marta Ruiz · ****678Z"),
            a => a.Should().Contain("Marta Ruiz · ****001R"));
    }

    private IRenderedComponent<Inicio> ConRequerimientos(IReadOnlyList<RequerimientoTecDto> filas,
        string rol = Roles.Administrador, string cultura = "es-ES", bool esTec = true, ProximoVencimientoDto? proximo = null) =>
        ConLecturaDeRequerimientos(filas, rol, cultura, esTec, proximo);

    /// <param name="respuesta">Las filas, o la tarea que las traerá.</param>
    private IRenderedComponent<Inicio> ConLecturaDeRequerimientos(object respuesta,
        string rol = Roles.Administrador, string cultura = "es-ES", bool esTec = true, ProximoVencimientoDto? proximo = null,
        int trabajadores = 1, object? panorama = null)
    {
        var registro = InboundServicios.Registrar(new ServiceCollection())
            .Select(d => d.ImplementationInstance).OfType<ComponenteDeInicio>()
            .Single(c => c.Componente == typeof(AvisoRequerimientosAlInicio));
        Services.AddSingleton(registro);
        Services.AddLogging();
        var filtro = new FiltroTec(esTec);
        Services.AddSingleton<IEsTenantTecInbound>(filtro);
        var lector = new MediadorPorFuncion(p => p is not ObtenerQuienLeeQuery ? respuesta
            : panorama is Exception fallo ? throw fallo : panorama);
        Services.AddSingleton<ISender>(lector);

        var cut = Renderizar(new MediadorDeInicio { Kpis = KpisACero() with { TrabajadoresActivos = trabajadores }, ProximoVencimiento = proximo },
            rol: rol, cultura: cultura);
        cut.FindComponents<AvisoRequerimientosAlInicio>().Should().ContainSingle();
        filtro.Consultas.Should().Be(rol == Roles.Administrador ? 1 : 0);
        if (rol == Roles.Administrador && esTec)
            lector.Enviadas.OfType<ObtenerRequerimientosTecQuery>().Should().ContainSingle().Which
                .Should().Be(new ObtenerRequerimientosTecQuery(ConVeredictos: true, AvisarSinPermiso: false));
        else
            lector.Enviadas.Should().BeEmpty();
        return cut;
    }

    private const string NadaPendiente = "Nada pendiente ahora mismo.";
    private const string CierrePendiente = "[data-estado=pendiente-de-modulo]";

    private static string Cierre(IRenderedComponent<Inicio> cut) =>
        cut.FindAll(".inicio-cierre:not([data-estado=sin-reclamaciones]) .inicio-cierre-texto").Should().ContainSingle().Which.TextContent.Trim();

    [Theory]
    [InlineData(1, "es-ES", "Tienes 1 documento de tus contratos de acceso por gestionar.", "Ver requerimientos →")]
    [InlineData(2, "es-ES", "Tienes 2 documentos de tus contratos de acceso por gestionar.", "Ver requerimientos →")]
    [InlineData(2, "ca-ES", "Tens 2 documents dels teus contractes d’accés per gestionar.", "Veure requeriments →")]
    public void Con_documentos_de_contratos_por_gestionar_el_cierre_los_cuenta_y_no_dice_que_no_hay_nada_pendiente(
        int cuantos, string cultura, string texto, string enlace)
    {
        var cut = ConRequerimientos(
            [.. Enumerable.Range(0, cuantos).Select(_ => PendienteDeSubir()), Validado(EstadoDocumento.Vigente)], cultura: cultura);

        Cierre(cut).Should().Be(texto);
        cut.Markup.Should().NotContain(NadaPendiente);
        cut.Find(CierrePendiente + " a").GetAttribute("href").Should().Be("/inbound/requerimientos");
        cut.Find(CierrePendiente + " a").TextContent.Trim().Should().Be(enlace);
        cut.FindAll(CierrePendiente + " .inicio-cierre-marca-neutra").Should().ContainSingle("no es una buena noticia: sin marca de éxito");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sin_datos_propios_todavia_Inicio_dice_lo_que_piden_los_contratos_de_acceso(bool pendiente)
    {
        const string SinDatos = "Este contexto todavía no tiene datos";
        IReadOnlyList<RequerimientoTecDto> filas = pendiente ? [PendienteDeSubir()] : [];
        var cut = ConLecturaDeRequerimientos(filas, trabajadores: 0);

        if (pendiente)
        {
            cut.Markup.Should().NotContain(SinDatos);
            Cierre(cut).Should().Be("Tienes 1 documento de tus contratos de acceso por gestionar.");
        }
        else
        {
            cut.Markup.Should().Contain(SinDatos, "control: sin nada pedido, la explicación de siempre");
        }
    }

    [Fact]
    public void El_cierre_con_documentos_por_gestionar_conserva_el_proximo_vencimiento()
    {
        var cut = ConRequerimientos([PendienteDeSubir()],
            proximo: new ProximoVencimientoDto("A. García", "Formación PRL", new DateOnly(2026, 8, 28), 12));

        Cierre(cut).Should().Be("Tienes 1 documento de tus contratos de acceso por gestionar. "
            + "Próximo vencimiento: Formación PRL de A. García, el 28/08/2026 (en 12 días).");
    }

    [Fact]
    public async Task Mientras_se_leen_los_requerimientos_el_cierre_no_adelanta_que_no_hay_nada_pendiente()
    {
        var lectura = new TaskCompletionSource<IReadOnlyList<RequerimientoTecDto>>();
        var cut = ConLecturaDeRequerimientos(lectura.Task);
        Cierre(cut).Should().Be("Comprobando los documentos de tus contratos de acceso…");

        await cut.InvokeAsync(() => lectura.SetResult([]));

        cut.WaitForAssertion(() => Cierre(cut).Should().Be(NadaPendiente));
    }

    [Fact]
    public void Si_no_se_pueden_leer_los_requerimientos_el_cierre_lo_dice()
    {
        Cierre(ConRequerimientos([PendienteDeSubir(), null!])).Should().Be("No se han podido comprobar los documentos de tus contratos de acceso.");
    }

    [Theory]
    [InlineData(Roles.Administrador, false)]
    [InlineData(Roles.GestorCae, true)]
    [InlineData(Roles.Consulta, true)]
    public void Para_los_demas_perfiles_y_Tenants_el_cierre_no_cambia(string rol, bool esTec)
    {
        var cut = ConRequerimientos([PendienteDeSubir()], rol, esTec: esTec);

        Cierre(cut).Should().Be(NadaPendiente);
        cut.FindAll(CierrePendiente).Should().BeEmpty();
    }

    [Fact]
    public async Task Al_retirar_la_seleccion_del_Tenant_se_retira_tambien_el_pendiente_declarado()
    {
        var cambios = 0;
        var pendientes = new PendientesDeInicio(() => cambios++);
        var seleccion = new SeleccionDeRequerimientos();
        var cut = RenderizarAviso(seleccion, pendientes: pendientes).Aviso;
        pendientes.Actual!.Texto.Should().Be("Tienes 1 documento de tus contratos de acceso por gestionar.");

        await cut.InvokeAsync(seleccion.Retirar);

        pendientes.Actual.Should().BeNull();
        pendientes.SinComprobar.Should().BeTrue("tras la retirada no se puede afirmar que no hay nada pendiente");
        cambios.Should().Be(6, "la espera, comprobando, el recuento, la respuesta y las dos de la retirada");
    }

    [Theory]
    [InlineData("es-ES", "Pendiente de subir")]
    [InlineData("ca-ES", "Pendent de pujar")]
    public void Inicio_enlaza_el_documento_pedido_que_falta(string cultura, string estado)
    {
        var fila = PendienteDeSubir();
        var cut = ConRequerimientos([fila], cultura: cultura);
        var enlace = cut.FindAll(EnlacesRequerimientos).Single();
        enlace.GetAttribute("href").Should().Be($"/inbound/requerimientos?detalle={fila.Id}");
        enlace.TextContent.Should().Contain(estado).And.Contain("Seguro").And.Contain("Montajes")
            .And.Contain(fila.ClienteEmpresarialNombre).And.Contain(fila.CentroNombre);
    }

    [Theory]
    [InlineData(false, false, "Rechazado")]
    [InlineData(true, false, "Incompleto")]
    [InlineData(true, true, "Incompleto")]
    public void Inicio_muestra_el_motivo_del_documento_que_hay_que_corregir(bool incompleto, bool sustituta, string estado)
    {
        var rechazo = new VeredictoRequerimientoTecDto(EstadoVeredictoTec.Rechazada, "Falta la firma.", DateTime.UtcNow, Guid.NewGuid(), incompleto);
        var fila = Fila("Formación", SujetoRequerimientoTec.Trabajador, "Ana", true, veredicto: sustituta
            ? new VeredictoRequerimientoTecDto(EstadoVeredictoTec.Aceptada, null, DateTime.UtcNow, Guid.NewGuid()) : rechazo)
            with
        { RechazoSustituta = sustituta ? rechazo : null };

        var enlace = ConRequerimientos([fila]).FindAll(EnlacesRequerimientos).Single();
        enlace.TextContent.Should().Contain("Formación").And.Contain("Ana").And.Contain(estado).And.Contain("Falta la firma.");
        enlace.GetAttribute("href").Should().Be($"/inbound/requerimientos?detalle={fila.Id}");
    }

    [Theory]
    [InlineData(EstadoDocumento.Proximo)]
    [InlineData(EstadoDocumento.Urgente)]
    public void Inicio_usa_la_vigencia_calculada_por_Requerimientos(EstadoDocumento estado)
    {
        var fila = Fila("Seguro", SujetoRequerimientoTec.Empresa, "Montajes", true,
            estadoDocumento: estado, vence: new DateOnly(2027, 1, 8));
        var enlace = ConRequerimientos([fila]).FindAll(EnlacesRequerimientos).Single();
        enlace.TextContent.Should().Contain("Vence el 08/01/2027");
        enlace.GetAttribute("href").Should().Be($"/inbound/requerimientos?detalle={fila.Id}");
    }

    [Theory]
    [InlineData(EstadoDocumento.Vencido, "es-ES", "Vencido")]
    [InlineData(EstadoDocumento.Vencido, "ca-ES", "Vençut")]
    [InlineData(EstadoDocumento.EnTolerancia, "es-ES", "Vencido · en tolerancia")]
    [InlineData(EstadoDocumento.EnTolerancia, "ca-ES", "Vençut · en tolerància")]
    public void Inicio_avisa_del_documento_validado_ya_vencido(EstadoDocumento estado, string cultura, string texto)
    {
        var fila = Validado(estado);
        var enlace = ConRequerimientos([fila], cultura: cultura).FindAll(EnlacesRequerimientos).Single();
        enlace.GetAttribute("href").Should().Be($"/inbound/requerimientos?detalle={fila.Id}");
        enlace.QuerySelector("span")!.TextContent.Should().Be(texto);
    }

    [Theory]
    [InlineData(EstadoLecturaTenantTce.Lee)]
    [InlineData(EstadoLecturaTenantTce.SinConsentimiento)]
    public void Un_documento_a_la_espera_que_vence_se_anuncia_lo_pueda_leer_o_no_el_Cliente(EstadoLecturaTenantTce lectura)
    {
        var fila = Fila("Seguro", SujetoRequerimientoTec.Empresa, "Montajes", true,
            estadoDocumento: EstadoDocumento.Urgente, vence: new DateOnly(2027, 1, 8));

        var cut = ConLecturaDeRequerimientos(new[] { fila }, panorama: LecturaParaEntregaTec.Panorama(fila.ContratoAccesoId, lectura));

        cut.FindAll(EnlacesRequerimientos).Should().ContainSingle().Which.TextContent.Should().Contain("Vence el 08/01/2027");
    }

    /// <summary>
    /// La lectura no entrega el veredicto de salud: la aptitud que el Cliente ya aceptó llega con la misma forma que la que aún
    /// no ha validado, y las dos por vencer se anuncian igual. «Por vencer» no está en la cola «Requiere atención»: llega a
    /// Inicio por este aviso.
    /// </summary>
    [Fact]
    public void Dos_aptitudes_a_la_espera_por_vencer_se_anuncian_en_Inicio_del_mismo_modo()
    {
        RequerimientoTecDto Aptitud(string trabajador) =>
            Fila("Certificado de aptitud médica", SujetoRequerimientoTec.Trabajador, trabajador, true,
                estadoDocumento: EstadoDocumento.Proximo, vence: new DateOnly(2027, 1, 8)) with
            { EsAptitudMedica = true };

        var cut = ConRequerimientos([Aptitud("Ana"), Aptitud("Luis")]);

        var textos = cut.FindAll(EnlacesRequerimientos).Select(a => a.QuerySelector("span")!.TextContent).ToList();
        textos.Should().Equal("Vence el 08/01/2027", "Vence el 08/01/2027");
        Cierre(cut).Should().Be("Tienes 2 documentos de tus contratos de acceso por gestionar.");
    }

    [Fact]
    public void Si_no_se_puede_saber_quien_lee_el_aviso_no_se_pierde()
    {
        var fila = Fila("Seguro", SujetoRequerimientoTec.Empresa, "Montajes", true,
            estadoDocumento: EstadoDocumento.Urgente, vence: new DateOnly(2027, 1, 8));

        var cut = ConLecturaDeRequerimientos(new[] { fila }, panorama: new InvalidOperationException("Fallo de lectura"));

        cut.FindAll(EnlacesRequerimientos).Should().ContainSingle();
    }

    [Fact]
    public void Un_documento_validado_vigente_no_genera_aviso()
    {
        var cut = ConRequerimientos([Validado(EstadoDocumento.Vigente)]);
        cut.FindComponent<AvisoRequerimientosAlInicio>().Markup.Should().BeEmpty();
    }

    [Fact]
    public void Si_falla_la_segunda_fila_se_descarta_tambien_el_primer_aviso()
    {
        var cut = ConRequerimientos([PendienteDeSubir(), null!]);
        cut.FindComponent<AvisoRequerimientosAlInicio>().Markup.Should().BeEmpty();
    }

    [Fact]
    public void El_administrador_de_un_Tenant_sin_participacion_Tec_no_consulta_requerimientos()
    {
        var cut = ConRequerimientos([PendienteDeSubir()], esTec: false);
        cut.FindComponent<AvisoRequerimientosAlInicio>().Markup.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sin_tareas_no_hay_tarjeta(bool vacio)
    {
        var cut = ConRequerimientos(vacio ? [] : [Fila("Seguro", SujetoRequerimientoTec.Empresa, "Montajes", true)]);
        cut.FindComponent<AvisoRequerimientosAlInicio>().Markup.Should().BeEmpty();
    }

    [Theory]
    [InlineData(Roles.GestorCae)]
    [InlineData(Roles.Consulta)]
    [InlineData(Roles.Cliente)]
    public void Sin_el_rol_de_Requerimientos_no_lee_ni_muestra_el_aviso(string rol)
    {
        var cut = ConRequerimientos([PendienteDeSubir()], rol);
        cut.FindComponent<AvisoRequerimientosAlInicio>().Markup.Should().BeEmpty();
    }

    private sealed class SeleccionDeRequerimientos : ITenantActual, IAvisoSeleccionRetirada
    {
        public Guid? TenantId { get; private set; } = Guid.NewGuid();
        public event Action<Guid>? TenantSeleccionadoRetirado;
        public bool HaySuscriptores => TenantSeleccionadoRetirado is not null;

        public void Retirar()
        {
            var anterior = TenantId!.Value;
            TenantId = null;
            TenantSeleccionadoRetirado?.Invoke(anterior);
        }
    }

    private (IRenderedComponent<AvisoRequerimientosAlInicio> Aviso, FiltroTec Filtro, MediadorPorFuncion Lector) RenderizarAviso(
        SeleccionDeRequerimientos seleccion, bool porEncargo = false, PendientesDeInicio? pendientes = null)
    {
        var filtro = new FiltroTec(true);
        var lector = new MediadorPorFuncion(_ => new[] { PendienteDeSubir() });
        Services.AddSingleton<ITenantActual>(seleccion);
        Services.AddSingleton<IEsTenantTecInbound>(filtro);
        Services.AddSingleton<ISender>(lector);
        Services.AddLocalization();
        Services.AddLogging();
        var autorizacion = AddAuthorization();
        autorizacion.SetAuthorized("ana").SetRoles(Roles.Administrador);
        if (porEncargo)
            autorizacion.SetClaims(new Claim(RolEfectivoDelWorkspaceMiddleware.TipoClaimEncargoAdministracion, Guid.NewGuid().ToString()));
        return (Render<AvisoRequerimientosAlInicio>(p =>
        {
            if (pendientes is not null)
                p.AddCascadingValue(pendientes);
        }), filtro, lector);
    }

    [Fact]
    public void Con_encargo_de_administracion_no_pleno_no_se_consulta_ni_se_muestra_el_aviso()
    {
        var (cut, filtro, lector) = RenderizarAviso(new SeleccionDeRequerimientos(), porEncargo: true);
        filtro.Consultas.Should().Be(0);
        lector.Enviadas.Should().BeEmpty();
        cut.Markup.Should().BeEmpty();
    }

    [Fact]
    public void Sin_Tenant_seleccionado_no_se_suscribe_ni_consulta_requerimientos()
    {
        var seleccion = new SeleccionDeRequerimientos();
        seleccion.Retirar();
        var (cut, filtro, lector) = RenderizarAviso(seleccion);
        seleccion.HaySuscriptores.Should().BeFalse();
        filtro.Consultas.Should().Be(0);
        lector.Enviadas.Should().BeEmpty();
        cut.Markup.Should().BeEmpty();
    }

    [Fact]
    public async Task Al_retirar_la_seleccion_del_Tenant_se_retiran_los_documentos()
    {
        var seleccion = new SeleccionDeRequerimientos();
        var cut = RenderizarAviso(seleccion).Aviso;
        cut.FindAll(EnlacesRequerimientos).Should().ContainSingle();

        await cut.InvokeAsync(seleccion.Retirar);

        cut.Markup.Should().BeEmpty();
    }
}
