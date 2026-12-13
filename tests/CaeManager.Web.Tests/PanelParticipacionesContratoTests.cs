using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnadirParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnularParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RetirarParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerActividadContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEmpresasContratistas;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRequisitosNoAplicaContrato;
using CaeManager.Application.Tenants.Queries.ObtenerPerfilVocabularioActual;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Components;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public sealed class PanelParticipacionesContratoTests : BunitContext
{
    private const string Panel = "[data-pieza=participaciones-contrato]";
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();
    private readonly ParticipacionContratoAccesoDto _primera =
        new(Guid.NewGuid(), Guid.NewGuid(), EstadoParticipacionContrato.Activa, DiaDeNegocio.Hoy().AddDays(-20), null);
    private readonly ParticipacionContratoAccesoDto _segunda =
        new(Guid.NewGuid(), Guid.NewGuid(), EstadoParticipacionContrato.Activa, DiaDeNegocio.Hoy().AddDays(-5), null);
    private readonly Mediador _mediador = new();

    private async Task<IRenderedComponent<ContratoAccesoDetalle>> AbrirAsync(
        ParticipacionContratoAccesoDto[] filas, string rol = Roles.GestorCae, bool abierto = true, bool vinculado = false)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.ConRolDeEscritura(rol);
        _mediador.Rol = rol;
        Services.AddLocalization();
        Services.AddSingleton<IMediator>(_mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ITenantActual>(_ => new SeleccionEmpresaGestionadaDePrueba());
        Services.AddSingleton<ICurrentUserService>(_mediador);
        Services.AddScoped<ResolutorContratosAcceso>();
        Services.AddScoped<IActividadDeContratoAcceso, ActividadDeContratoAccesoConBackend>();
        Services.AddSingleton<AntiforgeryStateProvider>(new Antifalsificacion());

        _mediador.Contrato = new ContratoAccesoDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), _primera.EmpresaContratistaId,
            _primera.FechaAlta, null, abierto ? null : _hoy, abierto, abierto, null, Guid.NewGuid(),
            abierto ? EstadoContratoAcceso.Activo : EstadoContratoAcceso.Finalizado, null, null, null, null, null, null, filas, Vinculado: vinculado);
        _mediador.NombresPorParticipacion[_primera.Id] = "Montajes";
        _mediador.Opciones = [
            new(_primera.EmpresaContratistaId, "Montajes", "B12345674"),
            new(_segunda.EmpresaContratistaId, "Andamios", "B10380186"),
            new(_mediador.Contrato.ClienteEmpresarialId, "Logística", null),
        ];

        var cut = Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, _mediador.Contrato.Id));
        cut.WaitForAssertion(() => cut.FindAll("[role=tab]").Should().ContainSingle(t => t.TextContent.Contains("Participaciones")));
        await cut.FindAll("[role=tab]").Single(t => t.TextContent.Contains("Participaciones")).ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.Find(Panel));
        return cut;
    }

    private static Task PulsarAsync(IRenderedComponent<ContratoAccesoDetalle> cut, string texto, string zona = Panel) =>
        cut.FindAll($"{zona} button").Single(b => b.TextContent.Trim() == texto).ClickAsync(new MouseEventArgs());

    private static Task FechaAsync(IRenderedComponent<ContratoAccesoDetalle> cut, DateOnly fecha) =>
        cut.Find("input[data-campo-fecha]").InputAsync(new ChangeEventArgs { Value = MascaraFecha.Formatear(fecha) });

    [Fact]
    public async Task Anadir_otra_Empresa_contratista_envia_la_fecha_y_la_version_y_relee_las_dos_Participaciones()
    {
        var cut = await AbrirAsync([_primera]);
        var inicial = _mediador.Contrato;
        await PulsarAsync(cut, "Añadir Participación");
        cut.FindAll("select option").Select(o => o.GetAttribute("value")).Should()
            .Equal(string.Empty, _segunda.EmpresaContratistaId.ToString());
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = _segunda.EmpresaContratistaId.ToString() });
        await FechaAsync(cut, _segunda.FechaAlta);
        _mediador.Contrato = inicial with { Version = Guid.NewGuid(), Participaciones = [_primera, _segunda] };
        _mediador.NombresPorParticipacion[_segunda.Id] = "Andamios del Ebro";
        await PulsarAsync(cut, "Añadir Participación", ".modal-pie");

        _mediador.Enviadas.OfType<AnadirParticipacionContratoAccesoCommand>().Should().ContainSingle()
            .Which.Should().Be(new AnadirParticipacionContratoAccesoCommand(inicial.Id, _segunda.EmpresaContratistaId, _segunda.FechaAlta, inicial.Version));
        cut.FindAll($"{Panel} tbody tr").Should().HaveCount(2);
        cut.Find($"{Panel} tbody tr:first-child").TextContent.Should().Contain("Montajes");
        cut.Find($"{Panel} tbody tr:last-child").TextContent.Should().Contain("Andamios del Ebro")
            .And.Contain(MascaraFecha.Formatear(_segunda.FechaAlta));
    }

    [Fact]
    public async Task El_dialogo_avisa_de_que_hay_algo_escrito_solo_si_cambio_algo()
    {
        var cut = await AbrirAsync([_primera]);
        await PulsarAsync(cut, "Añadir Participación");
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = _segunda.EmpresaContratistaId.ToString() });
        cut.FindComponent<DialogoConfirmacion>().Instance.HayCambios!().Should().BeTrue();
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = string.Empty });
        cut.FindComponent<DialogoConfirmacion>().Instance.HayCambios!().Should().BeFalse();
        await FechaAsync(cut, _hoy);
        cut.FindComponent<DialogoConfirmacion>().Instance.HayCambios!().Should().BeTrue();
    }

    [Fact]
    public async Task Las_opciones_de_una_lectura_anterior_no_abren_el_dialogo()
    {
        var cut = await AbrirAsync([_primera]);
        _mediador.Espera = (typeof(ObtenerEmpresasContratistasQuery), new TaskCompletionSource());
        var pulsado = PulsarAsync(cut, "Añadir Participación");
        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<ObtenerEmpresasContratistasQuery>().Should().ContainSingle());
        Releer(cut);
        _mediador.Espera.Value.Fin.SetResult();
        await pulsado;

        cut.FindAll(".modal-pie").Should().BeEmpty();
        cut.FindAll($"{Panel} [role=alert]").Should().BeEmpty();
        _mediador.Espera = null;
        await PulsarAsync(cut, "Añadir Participación");
        cut.FindAll(".modal-pie").Should().ContainSingle();
    }

    [Fact]
    public async Task Si_se_pide_finalizar_mientras_llegan_las_opciones_el_alta_no_abre_otro_dialogo()
    {
        var cut = await AbrirAsync([_primera]);
        _mediador.Espera = (typeof(ObtenerEmpresasContratistasQuery), new TaskCompletionSource());
        var alta = PulsarAsync(cut, "Añadir Participación");
        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<ObtenerEmpresasContratistasQuery>().Should().ContainSingle());
        await PulsarAsync(cut, "Finalizar", ".cabecera-identidad-acciones");
        cut.Find("[role=dialog]").TextContent.Should().Contain("Finalizar contrato");
        _mediador.Espera.Value.Fin.SetResult();
        await alta;

        cut.FindAll("[role=dialog]").Should().ContainSingle().Which.TextContent.Should().Contain("Finalizar contrato");
        _mediador.Espera = null;
        await PulsarAsync(cut, "Añadir Participación");
        _mediador.Enviadas.OfType<ObtenerEmpresasContratistasQuery>().Should().ContainSingle();
        await PulsarAsync(cut, "Cancelar", ".modal-pie");
        await PulsarAsync(cut, "Añadir Participación");
        cut.FindAll("[role=dialog]").Should().ContainSingle().Which.TextContent.Should().Contain("Añadir Participación");
    }

    [Theory]
    [InlineData("Finalizar")]
    [InlineData("Editar")]
    public async Task Una_pulsacion_de_cabecera_no_abre_otro_dialogo_sobre_el_alta(string accion)
    {
        var cut = await AbrirAsync([_primera]);
        await PulsarAsync(cut, "Añadir Participación");
        await PulsarAsync(cut, accion, ".cabecera-identidad-acciones");

        cut.FindAll("[role=dialog]").Should().ContainSingle().Which.TextContent.Should().Contain("Añadir Participación");
    }

    [Fact]
    public async Task Un_repintado_conserva_el_dialogo_y_una_lectura_nueva_lo_cierra()
    {
        var cut = await AbrirAsync([_primera]);
        await PulsarAsync(cut, "Añadir Participación");
        cut.FindComponent<PanelParticipacionesContrato>().Render(p => p.Add(c => c.Contrato, _mediador.Contrato));
        cut.FindAll(".modal-pie").Should().ContainSingle();

        Releer(cut);
        cut.FindAll(".modal-pie").Should().BeEmpty();
    }

    [Fact]
    public async Task El_rechazo_que_llega_tras_releer_la_ficha_se_avisa_fuera_del_dialogo()
    {
        var cut = await AbrirAsync([_primera, _segunda]);
        await PulsarAsync(cut, "Retirar Participación", $"{Panel} tbody tr:first-child");
        _mediador.ResultadoSalida = Result.Fallo(Error.Crear("Prueba.Rechazo", "La retirada no es posible."));
        _mediador.Espera = (typeof(RetirarParticipacionContratoAccesoCommand), new TaskCompletionSource());
        var pulsado = PulsarAsync(cut, "Retirar Participación", ".modal-pie");
        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<RetirarParticipacionContratoAccesoCommand>().Should().ContainSingle());
        Releer(cut);
        _mediador.Espera.Value.Fin.SetResult();
        await pulsado;

        Services.GetRequiredService<ToastService>().Mensajes.Should()
            .ContainSingle(m => m.Mensaje == "La retirada no es posible." && m.Tono == TonoToast.Error);
    }

    [Fact]
    public async Task Si_falla_la_recarga_y_se_desmonta_el_panel_el_rechazo_se_avisa_una_sola_vez()
    {
        var cut = await AbrirAsync([_primera, _segunda], vinculado: true);
        await cut.FindAll("[role=tab]").Single(t => t.TextContent.Contains("Trabajadores")).ClickAsync(new MouseEventArgs());
        var lectura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Espera = (typeof(ObtenerContratoAccesoPorIdQuery), lectura);
        var recarga = PulsarAsync(cut, "Actualizar la lista", "[data-pieza=asignaciones]");
        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().HaveCount(2));

        await cut.FindAll("[role=tab]").Single(t => t.TextContent.Contains("Participaciones")).ClickAsync(new MouseEventArgs());
        await PulsarAsync(cut, "Retirar Participación", $"{Panel} tbody tr:first-child");
        _mediador.ResultadoSalida = Result.Fallo(Error.Crear("Prueba.Rechazo", "La retirada no es posible."));
        _mediador.Espera = (typeof(RetirarParticipacionContratoAccesoCommand), new TaskCompletionSource());
        var retirada = PulsarAsync(cut, "Retirar Participación", ".modal-pie");
        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<RetirarParticipacionContratoAccesoCommand>().Should().ContainSingle());
        lectura.SetException(new InvalidOperationException());
        await recarga;
        cut.Markup.Should().Contain("No se pudieron cargar los contratos de acceso");
        cut.FindComponents<PanelParticipacionesContrato>().Should().BeEmpty();

        _mediador.Espera.Value.Fin.SetResult();
        await retirada;
        Services.GetRequiredService<ToastService>().Mensajes.Should()
            .ContainSingle(m => m.Mensaje == "La retirada no es posible." && m.Tono == TonoToast.Error);
    }

    private void Releer(IRenderedComponent<ContratoAccesoDetalle> cut)
    {
        _mediador.Contrato = _mediador.Contrato with { Version = Guid.NewGuid() };
        cut.FindComponent<PanelParticipacionesContrato>().Render(p => p.Add(c => c.Contrato, _mediador.Contrato));
    }

    [Fact]
    public async Task El_reingreso_exige_un_alta_posterior_a_la_ultima_retirada()
    {
        var retirada = _segunda with { Estado = EstadoParticipacionContrato.Retirada, FechaRetirada = _hoy.AddDays(-2) };
        var cut = await AbrirAsync([_primera, retirada]);
        await PulsarAsync(cut, "Añadir Participación");
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = retirada.EmpresaContratistaId.ToString() });
        await FechaAsync(cut, _hoy.AddDays(-2));
        await PulsarAsync(cut, "Añadir Participación", ".modal-pie");
        _mediador.Enviadas.OfType<AnadirParticipacionContratoAccesoCommand>().Should().BeEmpty();

        await FechaAsync(cut, _hoy.AddDays(-1));
        await PulsarAsync(cut, "Añadir Participación", ".modal-pie");
        _mediador.Enviadas.OfType<AnadirParticipacionContratoAccesoCommand>().Should().ContainSingle()
            .Which.FechaAlta.Should().Be(_hoy.AddDays(-1));
    }

    [Fact]
    public async Task Un_Id_ajeno_al_selector_no_llega_al_comando_de_alta()
    {
        var cut = await AbrirAsync([_primera]);
        await PulsarAsync(cut, "Añadir Participación");
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = Guid.NewGuid().ToString() });
        await FechaAsync(cut, _hoy);
        await PulsarAsync(cut, "Añadir Participación", ".modal-pie");

        _mediador.Enviadas.OfType<AnadirParticipacionContratoAccesoCommand>().Should().BeEmpty();
        cut.Find(".campo-mensaje-error").TextContent.Should().Contain("Elige una Empresa contratista");
    }

    [Fact]
    public async Task Una_Participacion_futura_no_cubre_la_retirada_de_la_que_ya_empezo_y_se_anula_por_su_Id()
    {
        _mediador.PermiteHistorial = true;
        var futura = _segunda with { FechaAlta = _hoy.AddDays(2) };
        _mediador.NombresPorParticipacion[futura.Id] = "Andamios del Ebro";
        var cut = await AbrirAsync([_primera, futura]);
        var contrato = _mediador.Contrato;
        cut.Find(Panel).TextContent.Should().Contain("Futura").And.NotContain("Retirar Participación");
        await PulsarAsync(cut, "Abrir consulta del historial", Historial);
        cut.FindAll($"{Historial} select")[0].TextContent.Should().Contain("Andamios del Ebro · Futura");
        await PulsarAsync(cut, "Anular Participación");
        cut.Find(".modal-contenido").TextContent.Should().Contain("Andamios del Ebro · Alta prevista");
        _mediador.Contrato = contrato with { Version = Guid.NewGuid(), Participaciones = [_primera, futura with { Estado = EstadoParticipacionContrato.Anulada }] };
        await PulsarAsync(cut, "Anular Participación", ".modal-pie");

        _mediador.Enviadas.OfType<AnularParticipacionContratoAccesoCommand>().Should().ContainSingle()
            .Which.Should().Be(new AnularParticipacionContratoAccesoCommand(contrato.Id, futura.Id, contrato.Version));
        cut.Find(Panel).TextContent.Should().Contain("Anulada").And.NotContain("Anular Participación");
        cut.Find($"{Panel} tbody tr:last-child").TextContent.Should().Contain("Andamios del Ebro");
    }

    [Fact]
    public async Task La_retirada_exige_relevo_ese_dia_y_conserva_la_fecha_en_el_historial()
    {
        var cut = await AbrirAsync([_primera, _segunda]);
        var contrato = _mediador.Contrato;
        await PulsarAsync(cut, "Retirar Participación", $"{Panel} tbody tr:first-child");
        await FechaAsync(cut, _segunda.FechaAlta.AddDays(-1));
        await PulsarAsync(cut, "Retirar Participación", ".modal-pie");
        _mediador.Enviadas.OfType<RetirarParticipacionContratoAccesoCommand>().Should().BeEmpty();

        await FechaAsync(cut, _segunda.FechaAlta);
        var retirada = _primera with { Estado = EstadoParticipacionContrato.Retirada, FechaRetirada = _segunda.FechaAlta };
        _mediador.Contrato = contrato with { Version = Guid.NewGuid(), Participaciones = [retirada, _segunda] };
        await PulsarAsync(cut, "Retirar Participación", ".modal-pie");

        _mediador.Enviadas.OfType<RetirarParticipacionContratoAccesoCommand>().Should().ContainSingle()
            .Which.Should().Be(new RetirarParticipacionContratoAccesoCommand(contrato.Id, _primera.Id, _segunda.FechaAlta, contrato.Version));
        cut.Find($"{Panel} tbody tr:first-child").TextContent.Should().Contain("Retirada").And.Contain(MascaraFecha.Formatear(_segunda.FechaAlta));
        cut.Find(Panel).TextContent.Should().NotContain("Retirar Participación");
    }

    [Theory]
    [InlineData(-5)]
    [InlineData(5)]
    public async Task El_historial_no_permite_sacar_la_ultima_Participacion_activa(int dias)
    {
        var cut = await AbrirAsync([_primera with { Estado = EstadoParticipacionContrato.Anulada }, _segunda with { FechaAlta = _hoy.AddDays(dias) }]);
        cut.Find(Panel).TextContent.Should().Contain("Anulada").And.Contain("Añadir Participación")
            .And.NotContain("Anular Participación").And.NotContain("Retirar Participación");
    }

    [Fact]
    public async Task El_conflicto_recarga_la_version_y_no_repite_la_anulacion_sin_confirmacion()
    {
        var cut = await AbrirAsync([_primera, _segunda with { FechaAlta = _hoy.AddDays(3) }]);
        var inicial = _mediador.Contrato;
        await PulsarAsync(cut, "Anular Participación");
        _mediador.ResultadoSalida = Result.Fallo(ConcurrenciaOptimista.Conflicto("este contrato de acceso"));
        _mediador.Contrato = inicial with { Version = Guid.NewGuid() };
        await PulsarAsync(cut, "Anular Participación", ".modal-pie");
        _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().HaveCount(2);
        _mediador.Enviadas.OfType<AnularParticipacionContratoAccesoCommand>().Should().ContainSingle();
        cut.FindAll(".modal-pie").Should().BeEmpty();

        _mediador.ResultadoSalida = Result.Exito();
        await PulsarAsync(cut, "Anular Participación");
        await PulsarAsync(cut, "Anular Participación", ".modal-pie");
        _mediador.Enviadas.OfType<AnularParticipacionContratoAccesoCommand>().Select(c => c.Version)
            .Should().Equal(inicial.Version, _mediador.Contrato.Version);
    }

    [Fact]
    public async Task Una_Empresa_fuera_del_ambito_efectivo_conserva_su_fila_sin_usar_el_nombre_ni_el_CIF_del_selector()
    {
        var cut = await AbrirAsync([_primera, _segunda]);
        var segunda = cut.Find($"{Panel} tbody tr:last-child");
        segunda.TextContent.Should().Contain("Empresa no disponible · Participación 2").And.Contain(MascaraFecha.Formatear(_segunda.FechaAlta));
        _mediador.Enviadas.OfType<ObtenerEmpresasContratistasQuery>().Should().BeEmpty();
        await PulsarAsync(cut, "Añadir Participación");
        cut.Markup.Should().NotContain("Andamios").And.NotContain("B10380186").And.NotContain(_segunda.EmpresaContratistaId.ToString());
    }

    [Fact]
    public async Task Sin_datos_de_presentacion_la_ficha_se_abre_sin_nombres()
    {
        _mediador.SinDatos = true;

        var cut = await AbrirAsync([_primera, _segunda]);

        cut.Find($"{Panel} tbody tr:first-child").TextContent.Should().Contain("Empresa no disponible · Participación 1");
        cut.FindAll($"{Panel} tbody tr").Should().HaveCount(2);
    }

    [Fact]
    public async Task Cada_accion_dice_sobre_que_Participacion_actua()
    {
        var cut = await AbrirAsync([_primera, _segunda]);

        cut.FindAll($"{Panel} tbody button").Select(b => b.GetAttribute("aria-label")).Should()
            .Equal("Retirar Participación: Montajes", "Retirar Participación: Empresa no disponible · Participación 2");
    }

    [Theory]
    [InlineData(Roles.Consulta, true)]
    [InlineData(Roles.GestorCae, false)]
    public async Task La_consulta_y_el_contrato_cerrado_muestran_las_filas_sin_acciones(string rol, bool abierto)
    {
        var cut = await AbrirAsync([_primera, _segunda], rol, abierto);
        cut.FindAll($"{Panel} tbody tr").Should().HaveCount(2);
        cut.FindAll($"{Panel} button").Should().BeEmpty();
        _mediador.Enviadas.OfType<ObtenerEmpresasContratistasQuery>().Should().BeEmpty();
    }

    private const string Historial = "[data-pieza=historial-cumplimiento]";

    [Fact]
    public async Task Sin_ambito_del_Tenant_entero_no_se_ofrece_historial_ni_se_leen_tipos_o_estados()
    {
        var cut = await AbrirAsync([_primera]);
        _mediador.Enviadas.OfType<PuedeConsultarHistorialContratoQuery>().Should().ContainSingle()
            .Which.ContratoAccesoId.Should().Be(_mediador.Contrato.Id);
        cut.FindAll(Historial).Should().BeEmpty();
        _mediador.Enviadas.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().BeEmpty();
        _mediador.Enviadas.OfType<ObtenerCumplimientoInboundAFechaQuery>().Should().BeEmpty();
    }

    [Fact]
    public async Task Si_falla_la_comprobacion_del_historial_se_avisa_sin_abrir_la_consulta()
    {
        _mediador.Espera = (typeof(PuedeConsultarHistorialContratoQuery), new TaskCompletionSource());
        _mediador.Espera.Value.Fin.SetException(new InvalidOperationException("detalle interno"));
        var cut = await AbrirAsync([_primera]);

        cut.FindComponent<HistorialCumplimientoContrato>().Find("[role=alert]").TextContent.Should()
            .Be("No se ha podido comprobar la disponibilidad del historial.");
        cut.FindAll(Historial).Should().BeEmpty();
        _mediador.Enviadas.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().BeEmpty();
        _mediador.Enviadas.OfType<ObtenerCumplimientoInboundAFechaQuery>().Should().BeEmpty();
    }

    [Fact]
    public async Task El_historial_ofrece_requisitos_e_inclusiones_sin_repetir_tipos_por_entidad()
    {
        _mediador.PermiteHistorial = true;
        var seguro = Guid.NewGuid();
        var formacion = Guid.NewGuid();
        _mediador.Inclusiones =
        [
            new(seguro, "Seguro", EntidadRequisito.Empresa, Ajuste()),
            new(_mediador.Tipo, "Certificado incluido", EntidadRequisito.Empresa, Ajuste()),
            new(formacion, "Formación", EntidadRequisito.Trabajador, Ajuste()),
        ];
        var cut = await AbrirAsync([_primera]);
        await PulsarAsync(cut, "Abrir consulta del historial", Historial);

        cut.Find(Historial).TextContent.Should().Contain("aunque su inclusión no estuviera vigente en la fecha elegida");
        Valores().Should().Equal(string.Empty, _mediador.Tipo.ToString(), seguro.ToString(), "otro");
        await cut.FindAll($"{Historial} select")[1].ChangeAsync(new ChangeEventArgs { Value = "otro" });
        Valores().Should().Equal(string.Empty, _mediador.Tipo.ToString(), formacion.ToString(), "otro");

        IEnumerable<string?> Valores() => cut.FindAll($"{Historial} select")[2].QuerySelectorAll("option")
            .Select(o => o.GetAttribute("value"));
        static AjusteContratoDto Ajuste() => new(Guid.NewGuid(), Guid.NewGuid(), DiaDeNegocio.Hoy(), null, "Inclusión", null, null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_la_lectura_de_tipos_falla_o_devuelve_nulo_se_puede_reintentar(bool falla)
    {
        _mediador.PermiteHistorial = true;
        var cut = await AbrirAsync([_primera]);
        if (falla)
        {
            _mediador.Espera = (typeof(ObtenerRequisitosNoAplicaContratoQuery), new TaskCompletionSource());
            _mediador.Espera.Value.Fin.SetException(new InvalidOperationException("detalle interno"));
        }
        else
            _mediador.TiposNulos = true;

        await PulsarAsync(cut, "Abrir consulta del historial", Historial);
        cut.Find($"{Historial} [role=alert]").TextContent.Should()
            .Be("No se han podido leer los tipos de documento. Vuelve a abrir la consulta.");
        cut.FindAll($"{Historial} select").Should().BeEmpty();
        _mediador.Enviadas.OfType<ObtenerCumplimientoInboundAFechaQuery>().Should().BeEmpty();

        _mediador.Espera = null;
        _mediador.TiposNulos = false;
        await PulsarAsync(cut, "Abrir consulta del historial", Historial);
        cut.FindAll($"{Historial} [role=alert]").Should().BeEmpty();
        cut.FindAll($"{Historial} select")[2].TextContent.Should().Contain("Certificado");
    }

    [Fact]
    public async Task El_fallo_tardio_de_acceso_a_otro_contrato_no_oculta_el_historial_actual()
    {
        _mediador.PermiteHistorial = true;
        var cut = await AbrirAsync([_primera]);
        var historial = cut.FindComponent<HistorialCumplimientoContrato>();
        var otro = _mediador.Contrato with { Id = Guid.NewGuid(), Participaciones = [_segunda] };
        var lectura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Espera = (typeof(PuedeConsultarHistorialContratoQuery), lectura);
        historial.Render(p => p.Add(c => c.Contrato, otro));
        cut.FindAll(Historial).Should().BeEmpty();
        _mediador.Enviadas.OfType<PuedeConsultarHistorialContratoQuery>().Last().ContratoAccesoId.Should().Be(otro.Id);

        _mediador.Espera = null;
        historial.Render(p => p.Add(c => c.Contrato, _mediador.Contrato));
        lectura.SetException(new InvalidOperationException());
        cut.WaitForAssertion(() => cut.FindAll(Historial).Should().ContainSingle());
        _mediador.Enviadas.OfType<PuedeConsultarHistorialContratoQuery>().Select(q => q.ContratoAccesoId)
            .Should().Equal(_mediador.Contrato.Id, otro.Id, _mediador.Contrato.Id);
    }

    [Fact]
    public async Task Los_tipos_tardios_del_contrato_anterior_no_abren_la_consulta_del_nuevo()
    {
        _mediador.PermiteHistorial = true;
        var cut = await AbrirAsync([_primera]);
        var lectura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Espera = (typeof(ObtenerRequisitosNoAplicaContratoQuery), lectura);
        var apertura = PulsarAsync(cut, "Abrir consulta del historial", Historial);
        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().ContainSingle());

        var otro = _mediador.Contrato with { Id = Guid.NewGuid(), Participaciones = [_segunda] };
        cut.FindComponent<HistorialCumplimientoContrato>().Render(p => p.Add(c => c.Contrato, otro));
        lectura.SetResult();
        await apertura;
        cut.WaitForAssertion(() => cut.Find(Historial).TextContent.Should().Contain("Abrir consulta del historial"));
        cut.FindAll($"{Historial} select").Should().BeEmpty();
        await PulsarAsync(cut, "Abrir consulta del historial", Historial);
        _mediador.Enviadas.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Select(q => q.ContratoAccesoId)
            .Should().Equal(_mediador.Contrato.Id, otro.Id);
        cut.Find(Historial).TextContent.Should().NotContain("aunque su inclusión");
    }

    private async Task<(IRenderedComponent<ContratoAccesoDetalle> Ficha, TaskCompletionSource Lectura, Task Consulta)>
        ConsultarConRespuestaPendienteAsync(bool elegirSegunda = false)
    {
        _mediador.PermiteHistorial = true;
        _mediador.LeerHistorial = () => new(EstadoAptitudInbound.Apto, null, null);
        var cut = await AbrirAsync(elegirSegunda ? [_primera, _segunda] : [_primera]);
        await PulsarAsync(cut, "Abrir consulta del historial", Historial);
        if (elegirSegunda)
            await cut.FindAll($"{Historial} select")[0].ChangeAsync(new ChangeEventArgs { Value = _segunda.Id.ToString() });
        await cut.FindAll($"{Historial} select")[2].ChangeAsync(new ChangeEventArgs { Value = _mediador.Tipo.ToString() });
        var lectura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Espera = (typeof(ObtenerCumplimientoInboundAFechaQuery), lectura);
        var consulta = PulsarAsync(cut, "Consultar cumplimiento", Historial);
        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<ObtenerCumplimientoInboundAFechaQuery>().Should().ContainSingle());
        _mediador.Espera = null;
        return (cut, lectura, consulta);
    }

    [Theory]
    [InlineData("Fin contratado", false)]
    [InlineData("Fin contratado", true)]
    [InlineData("Estado efectivo", false)]
    [InlineData("Estado efectivo", true)]
    [InlineData("Cierre real", false)]
    [InlineData("Cierre real", true)]
    [InlineData("Finalización", false)]
    [InlineData("Finalización", true)]
    [InlineData("Retirada", false)]
    [InlineData("Retirada", true)]
    public async Task Al_cambiar_la_vigencia_se_descarta_el_apto_y_se_conserva_la_seleccion(string cambio, bool pendiente)
    {
        var (cut, lectura, consulta) = await ConsultarConRespuestaPendienteAsync(elegirSegunda: true);
        var historial = cut.FindComponent<HistorialCumplimientoContrato>();
        var primeraRetirada = _primera with { Estado = EstadoParticipacionContrato.Retirada, FechaRetirada = _hoy };
        var inicial = _mediador.Contrato with
        {
            Version = Guid.NewGuid(),
            Participaciones = [primeraRetirada, _segunda]
        };
        historial.Render(p => p.Add(c => c.Contrato, inicial));
        if (!pendiente)
        {
            lectura.SetResult();
            await consulta;
            cut.Find($"{Historial} [role=status]").TextContent.Should().Contain("Apto");
        }

        var releido = cambio switch
        {
            "Fin contratado" => inicial with { FechaFin = _hoy.AddDays(-1) },
            "Estado efectivo" => inicial with { Estado = EstadoContratoAcceso.Suspendido },
            "Cierre real" => inicial with { FechaCierreReal = _hoy },
            "Finalización" => inicial with { Estado = EstadoContratoAcceso.Finalizado, FechaCierreReal = _hoy },
            "Retirada" => inicial with
            {
                Participaciones = [primeraRetirada, _segunda with { Estado = EstadoParticipacionContrato.Retirada, FechaRetirada = _hoy }]
            },
            _ => throw new ArgumentOutOfRangeException(nameof(cambio)),
        };
        historial.Render(p => p.Add(c => c.Contrato, releido));
        if (pendiente)
        {
            lectura.SetResult();
            await consulta;
        }

        cut.FindAll($"{Historial} [role=status]").Should().BeEmpty();
        _mediador.LeerHistorial = () => null;
        await PulsarAsync(cut, "Consultar cumplimiento", Historial);
        var peticion = new ObtenerCumplimientoInboundAFechaQuery(inicial.Id, _segunda.Id, null, _mediador.Tipo, _hoy);
        _mediador.Enviadas.OfType<ObtenerCumplimientoInboundAFechaQuery>().Should().Equal(peticion, peticion);
        cut.Find($"{Historial} [role=status]").TextContent.Should().Contain("No hay datos disponibles");
    }

    [Fact]
    public async Task Al_cambiar_de_contrato_la_ficha_espera_la_lectura_y_no_hereda_el_estado_anterior()
    {
        var (cut, lectura, consulta) = await ConsultarConRespuestaPendienteAsync();
        var anterior = _mediador.Contrato.Id;
        _mediador.Contrato = _mediador.Contrato with { Id = Guid.NewGuid(), Participaciones = [_segunda] };
        cut.Render(p => p.Add(c => c.Id, _mediador.Contrato.Id));
        cut.FindComponents<HistorialCumplimientoContrato>().Should().BeEmpty();
        _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().ContainSingle().Which.Id.Should().Be(anterior);

        lectura.SetResult();
        await consulta;
        cut.WaitForAssertion(() => cut.Find(Historial).TextContent.Should().Contain("Abrir consulta del historial"));
        _mediador.Enviadas.OfType<PuedeConsultarHistorialContratoQuery>().Select(q => q.ContratoAccesoId)
            .Should().Equal(anterior, _mediador.Contrato.Id);
        cut.FindAll($"{Historial} [role=status]").Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Volver_a_la_fecha_inicial_descarta_el_resultado_o_el_error_de_la_consulta_anterior(bool falla)
    {
        var (cut, lectura, consulta) = await ConsultarConRespuestaPendienteAsync();
        await FechaAsync(cut, _hoy.AddDays(-1));
        await FechaAsync(cut, _hoy);
        if (falla) lectura.SetException(new InvalidOperationException());
        else lectura.SetResult();
        await consulta;

        cut.FindAll($"{Historial} [role=status], {Historial} [role=alert]").Should().BeEmpty();
        await PulsarAsync(cut, "Consultar cumplimiento", Historial);
        _mediador.Enviadas.OfType<ObtenerCumplimientoInboundAFechaQuery>().Select(q => q.Fecha).Should().Equal(_hoy, _hoy);
        cut.Find($"{Historial} [role=status]").TextContent.Should().Contain("Apto");
    }

    [Fact]
    public async Task El_panel_espera_el_turno_del_historial_y_descarta_el_alta_si_se_relee_el_contrato()
    {
        _mediador.PermiteHistorial = true;
        var cut = await AbrirAsync([_primera]);
        var lectura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Espera = (typeof(ObtenerRequisitosNoAplicaContratoQuery), lectura);
        var apertura = PulsarAsync(cut, "Abrir consulta del historial", Historial);
        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().ContainSingle());
        var alta = PulsarAsync(cut, "Añadir Participación");
        cut.WaitForAssertion(() => cut.FindAll($"{Panel} button").Single(b => b.TextContent.Trim() == "Añadir Participación")
            .HasAttribute("disabled").Should().BeTrue());
        _mediador.Enviadas.OfType<ObtenerEmpresasContratistasQuery>().Should().BeEmpty();
        Releer(cut);
        lectura.SetResult();
        await Task.WhenAll(apertura, alta);

        _mediador.Enviadas.OfType<ObtenerEmpresasContratistasQuery>().Should().BeEmpty();
        cut.FindAll(".modal-pie").Should().BeEmpty();
        await PulsarAsync(cut, "Añadir Participación");
        _mediador.Enviadas.OfType<ObtenerEmpresasContratistasQuery>().Should().ContainSingle();
    }

    [Fact]
    public async Task La_respuesta_tardia_de_una_Participacion_anulada_no_se_atribuye_a_la_que_queda()
    {
        _mediador.PermiteHistorial = true;
        var futura = _segunda with { FechaAlta = _hoy.AddDays(2) };
        var cut = await AbrirAsync([_primera, futura]);
        await PulsarAsync(cut, "Abrir consulta del historial", Historial);
        await cut.FindAll($"{Historial} select")[0].ChangeAsync(new ChangeEventArgs { Value = futura.Id.ToString() });
        await cut.FindAll($"{Historial} select")[2].ChangeAsync(new ChangeEventArgs { Value = _mediador.Tipo.ToString() });
        var lectura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Espera = (typeof(ObtenerCumplimientoInboundAFechaQuery), lectura);
        var consulta = PulsarAsync(cut, "Consultar cumplimiento", Historial);
        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<ObtenerCumplimientoInboundAFechaQuery>()
            .Should().ContainSingle().Which.ParticipacionId.Should().Be(futura.Id));

        var releido = _mediador.Contrato with
        {
            Version = Guid.NewGuid(),
            Participaciones = [_primera, futura with { Estado = EstadoParticipacionContrato.Anulada }]
        };
        cut.FindComponent<HistorialCumplimientoContrato>().Render(p => p.Add(c => c.Contrato, releido));
        lectura.SetResult();
        await consulta;

        cut.FindAll($"{Historial} [role=status]").Should().BeEmpty();
        cut.FindAll($"{Historial} select")[0].QuerySelectorAll("option").Should().ContainSingle()
            .Which.GetAttribute("value").Should().Be(_primera.Id.ToString());
        await PulsarAsync(cut, "Consultar cumplimiento", Historial);
        _mediador.Enviadas.OfType<ObtenerCumplimientoInboundAFechaQuery>().Last().ParticipacionId.Should().Be(_primera.Id);
        cut.Find($"{Historial} [role=status]").TextContent.Should().Contain("No hay datos disponibles");
    }

    [Fact]
    public async Task Al_releer_la_ficha_se_conserva_la_Participacion_elegida_si_sigue_en_el_historial()
    {
        _mediador.PermiteHistorial = true;
        var cut = await AbrirAsync([_primera, _segunda]);
        await PulsarAsync(cut, "Abrir consulta del historial", Historial);
        await cut.FindAll($"{Historial} select")[0].ChangeAsync(new ChangeEventArgs { Value = _segunda.Id.ToString() });
        await PulsarAsync(cut, "Retirar Participación", $"{Panel} tbody tr:first-child");
        var retirada = _primera with { Estado = EstadoParticipacionContrato.Retirada, FechaRetirada = _hoy };
        _mediador.Contrato = _mediador.Contrato with { Version = Guid.NewGuid(), Participaciones = [retirada, _segunda] };
        var lectura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Espera = (typeof(ObtenerContratoAccesoPorIdQuery), lectura);
        var recarga = PulsarAsync(cut, "Retirar Participación", ".modal-pie");
        cut.WaitForAssertion(() => cut.FindComponents<HistorialCumplimientoContrato>().Should().BeEmpty());
        lectura.SetResult();
        await recarga;

        await PulsarAsync(cut, "Abrir consulta del historial", Historial);
        cut.FindAll($"{Historial} select")[0].TextContent.Should().Contain("Montajes · Retirada");
        await cut.FindAll($"{Historial} select")[2].ChangeAsync(new ChangeEventArgs { Value = _mediador.Tipo.ToString() });
        await PulsarAsync(cut, "Consultar cumplimiento", Historial);
        _mediador.Enviadas.OfType<ObtenerCumplimientoInboundAFechaQuery>().Should().ContainSingle()
            .Which.ParticipacionId.Should().Be(_segunda.Id);
    }

    [Fact]
    public async Task Un_dia_cerrado_admite_la_Participacion_retirada_y_el_Trabajador_opcional_sin_inventar_datos_de_salud()
    {
        _mediador.PermiteHistorial = true;
        var retirada = _segunda with { Estado = EstadoParticipacionContrato.Retirada, FechaRetirada = _hoy };
        _mediador.NombresPorParticipacion[retirada.Id] = "Andamios";
        var cut = await AbrirAsync([_primera, retirada]);
        await PulsarAsync(cut, "Abrir consulta del historial", Historial);
        cut.Find(Historial).TextContent.Should().Contain("contrato completo").And.Contain("no se recalcula")
            .And.Contain("puede no coincidir con el informe actual")
            .And.Contain("solo cuenta a los Trabajadores confirmados con asignación vigente")
            .And.Contain("Andamios · Retirada");
        var ayer = _hoy.AddDays(-1);
        await cut.FindAll($"{Historial} select")[0].ChangeAsync(new ChangeEventArgs { Value = retirada.Id.ToString() });
        await FechaAsync(cut, ayer);
        await cut.FindAll($"{Historial} select")[2].ChangeAsync(new ChangeEventArgs { Value = _mediador.Tipo.ToString() });
        _mediador.LeerHistorial = () => new(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.Vencido, ayer);
        await PulsarAsync(cut, "Consultar cumplimiento", Historial);
        var empresa = new ObtenerCumplimientoInboundAFechaQuery(_mediador.Contrato.Id, retirada.Id, null, _mediador.Tipo, ayer);
        _mediador.Enviadas.OfType<ObtenerCumplimientoInboundAFechaQuery>().Should().Equal(empresa);
        cut.Find($"{Historial} [role=status]").TextContent.Should().Contain("No apto").And.Contain("Documento vencido")
            .And.Contain("Vencimiento el " + MascaraFecha.Formatear(ayer));

        await cut.FindAll($"{Historial} select")[1].ChangeAsync(new ChangeEventArgs { Value = "otro" });
        cut.FindAll($"{Historial} [role=status]").Should().BeEmpty();
        var trabajador = Guid.NewGuid();
        await cut.Find($"{Historial} input:not([data-campo-fecha])").InputAsync(new ChangeEventArgs { Value = trabajador.ToString() });
        await cut.FindAll($"{Historial} select")[2].ChangeAsync(new ChangeEventArgs { Value = _mediador.Tipo.ToString() });
        _mediador.LeerHistorial = () => new(EstadoAptitudInbound.NoApto, null, null);
        await PulsarAsync(cut, "Consultar cumplimiento", Historial);
        _mediador.Enviadas.OfType<ObtenerCumplimientoInboundAFechaQuery>().Should().Equal(empresa, empresa with { TrabajadorOrigenId = trabajador });
        cut.Find($"{Historial} [role=status]").TextContent.Trim().Should().Be($"Estado del requisito el {MascaraFecha.Formatear(ayer)} · No apto");
    }

    [Fact]
    public async Task El_selector_envia_el_Trabajador_de_origen_y_admite_un_tipo_que_ya_no_esta_en_los_requisitos()
    {
        _mediador.PermiteHistorial = true;
        var trabajador = Guid.NewGuid();
        _mediador.Asignaciones = [new(Guid.NewGuid(), trabajador, "Ana", "Sanz", null,
            EstadoAsignacionTrabajadorContrato.Confirmada, Guid.NewGuid(), DateTime.UnixEpoch, DateTime.UnixEpoch)];
        var cut = await AbrirAsync([_primera], vinculado: true);
        await PulsarAsync(cut, "Abrir consulta del historial", Historial);
        var sujetos = cut.FindAll($"{Historial} select")[1];
        sujetos.TextContent.Should().Contain("Ana Sanz");
        await sujetos.ChangeAsync(new ChangeEventArgs { Value = trabajador.ToString() });
        await cut.FindAll($"{Historial} select")[2].ChangeAsync(new ChangeEventArgs { Value = "otro" });
        var tipo = Guid.NewGuid();
        await cut.Find($"{Historial} input.campo-input").InputAsync(new ChangeEventArgs { Value = tipo.ToString() });
        await PulsarAsync(cut, "Consultar cumplimiento", Historial);
        _mediador.Enviadas.OfType<ObtenerCumplimientoInboundAFechaQuery>().Should().Equal(
            new ObtenerCumplimientoInboundAFechaQuery(_mediador.Contrato.Id, _primera.Id, trabajador, tipo, _hoy));
    }

    [Fact]
    public async Task El_dia_sin_datos_el_fallo_y_la_fecha_futura_no_dan_un_veredicto()
    {
        _mediador.PermiteHistorial = true;
        var cut = await AbrirAsync([_primera]);
        await PulsarAsync(cut, "Abrir consulta del historial", Historial);
        await cut.FindAll($"{Historial} select")[2].ChangeAsync(new ChangeEventArgs { Value = _mediador.Tipo.ToString() });
        await PulsarAsync(cut, "Consultar cumplimiento", Historial);
        cut.Find($"{Historial} [role=status]").TextContent.Should().Contain("No hay datos disponibles").And.NotContain("Estado del requisito");
        _mediador.LeerHistorial = () => throw new InvalidOperationException("detalle interno");
        await PulsarAsync(cut, "Consultar cumplimiento", Historial);
        cut.FindAll($"{Historial} [role=status]").Should().BeEmpty();
        cut.Find(Historial).TextContent.Should().Contain("No se ha podido leer el historial").And.NotContain("detalle interno");
        await FechaAsync(cut, _hoy.AddDays(1));
        cut.Find(Historial).TextContent.Should().Contain("días futuros").And.NotContain("No se ha podido leer");
        cut.FindAll($"{Historial} button").Single(b => b.TextContent.Contains("Consultar cumplimiento")).HasAttribute("disabled").Should().BeTrue();
        _mediador.Enviadas.OfType<ObtenerCumplimientoInboundAFechaQuery>().Should().HaveCount(2);
    }

    private sealed class Antifalsificacion : AntiforgeryStateProvider
    {
        public override AntiforgeryRequestToken? GetAntiforgeryToken() => null;
    }

    private sealed class Mediador : IMediator, ICurrentUserService
    {
        public bool PermiteHistorial { get; set; }
        public bool TiposNulos { get; set; }
        public IReadOnlyList<InclusionContratoDto> Inclusiones { get; set; } = [];
        public IReadOnlyList<AsignacionContratoAccesoDto> Asignaciones { get; set; } = [];
        public Guid Tipo { get; } = Guid.NewGuid();
        public Func<CumplimientoInboundAFechaDto?> LeerHistorial { get; set; } = () => null;
        public ContratoAccesoDto Contrato { get; set; } = default!;
        public Dictionary<Guid, string> NombresPorParticipacion { get; } = [];
        public bool SinDatos { get; set; }
        public (Type Peticion, TaskCompletionSource Fin)? Espera { get; set; }
        public IReadOnlyList<EmpresaContratistaOpcionDto> Opciones { get; set; } = [];
        public Result ResultadoSalida { get; set; } = Result.Exito();
        public string Rol { get; set; } = Roles.GestorCae;
        public ListaSegura<object> Enviadas { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            if (Espera is { } espera && espera.Peticion == request.GetType()) await espera.Fin.Task;
            object? respuesta = request switch
            {
                ObtenerContratoAccesoPorIdQuery q when q.Id == Contrato.Id => Contrato,
                ObtenerActividadContratosAccesoQuery => new Dictionary<Guid, int>(),
                PuedeConsultarHistorialContratoQuery => PermiteHistorial,
                ObtenerCumplimientoInboundAFechaQuery => LeerHistorial(),
                ObtenerRequisitosNoAplicaContratoQuery when TiposNulos => null,
                ObtenerRequisitosNoAplicaContratoQuery q => new RequisitosNoAplicaContratoDto(q.ContratoAccesoId, false, DiaDeNegocio.Hoy(),
                    [.. new[] { EntidadRequisito.Empresa, EntidadRequisito.Trabajador }.Select(entidad =>
                        new RequisitoNoAplicaContratoDto(Guid.NewGuid(), Guid.NewGuid(), TipoPlantillaRequisitos.DeCentro, Tipo,
                            "Certificado", entidad, OrigenRequisito.LegalN1, NivelExigencia.N1, true, false, []))]),
                ObtenerAsignacionesContratoAccesoQuery => Asignaciones,
                ObtenerCredencialesContratoAccesoQuery => new CredencialesContratoDto(true, DateTime.UnixEpoch, []),
                ObtenerDatosDeFilasContratoAccesoQuery when SinDatos => Array.Empty<DatosFilaContratoAccesoDto>(),
                ObtenerDatosDeFilasContratoAccesoQuery { IncluirNombresDeParticipaciones: true } => new DatosFilaContratoAccesoDto[]
                {
                    new(Contrato.Id, "Montajes", "B12345674", "Nave", "Logística")
                    {
                        NombresPorParticipacion = new Dictionary<Guid, string>(NombresPorParticipacion)
                    }
                },
                ObtenerEmpresasContratistasQuery => Opciones,
                ObtenerPerfilVocabularioActualQuery => PerfilVocabularioTenant.Consultora,
                AnadirParticipacionContratoAccesoCommand => Result.Exito(Guid.NewGuid()),
                AnularParticipacionContratoAccesoCommand or RetirarParticipacionContratoAccesoCommand => ResultadoSalida,
                _ => throw new NotSupportedException(request.GetType().Name),
            };
            if (respuesta is RequisitosNoAplicaContratoDto tipos && Inclusiones.Count > 0)
                respuesta = tipos with { Inclusiones = Inclusiones };
            return (TResponse)respuesta!;
        }

        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(Rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => throw new NotSupportedException();
    }
}
