using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActualizarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnadirParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnularParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RetirarParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerActividadContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEmpresasContratistas;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEstadoInvitacionAltaTec;
using CaeManager.Application.Tenants.Queries.ObtenerPerfilVocabularioActual;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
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
        ParticipacionContratoAccesoDto[] filas, string rol = Roles.GestorCae, bool abierto = true, bool vinculado = false,
        bool notasVisibles = true, string? notas = null, EstadoContratoAcceso estado = EstadoContratoAcceso.Activo,
        DateOnly? fin = null)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.ConRolDeEscritura(rol);
        _mediador.Rol = rol;
        Services.AddLocalization();
        Services.AddSingleton<IMediator>(_mediador);
        Services.AddSingleton<CaeManager.Application.Plataforma.ICoordenadaSesionPrivilegiada>(new CoordenadaSesionPrivilegiadaDePrueba(false));
        Services.AddScoped<ToastService>();
        Services.AddScoped<ITenantActual>(_ => new SeleccionEmpresaGestionadaDePrueba());
        Services.AddSingleton<ICurrentUserService>(_mediador);
        Services.AddScoped<ResolutorContratosAcceso>();
        Services.AddScoped<IActividadDeContratoAcceso, ActividadDeContratoAccesoConBackend>();
        Services.AddSingleton<AntiforgeryStateProvider>(new Antifalsificacion());

        _mediador.Contrato = new ContratoAccesoDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), _primera.EmpresaContratistaId,
            _primera.FechaAlta, fin, abierto ? null : _hoy, abierto, abierto && (fin is null || fin >= _hoy),
            notasVisibles ? notas : null, Guid.NewGuid(),
            abierto ? estado : EstadoContratoAcceso.Finalizado, null, null, null, null, null, null, filas, Vinculado: vinculado)
        { NotasVisibles = notasVisibles };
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
    [InlineData("Vincular contrato")]
    [InlineData("Editar fin y notas")]
    public async Task Una_pulsacion_de_cabecera_no_abre_otro_dialogo_sobre_el_alta(string accion)
    {
        var cut = await AbrirAsync([_primera]);
        await PulsarAsync(cut, "Añadir Participación");
        await PulsarAsync(cut, accion, ".cabecera-identidad-acciones");

        cut.FindAll("[role=dialog]").Should().ContainSingle().Which.TextContent.Should().Contain("Añadir Participación");
    }

    [Fact]
    public async Task El_editor_de_fin_y_notas_impide_abrir_el_alta_de_Participacion_y_otro_dialogo_de_cabecera()
    {
        var cut = await AbrirAsync([_primera]);
        await PulsarAsync(cut, "Editar fin y notas", ".cabecera-identidad-acciones");
        await PulsarAsync(cut, "Añadir Participación");
        await PulsarAsync(cut, "Vincular contrato", ".cabecera-identidad-acciones");

        _mediador.Enviadas.OfType<ObtenerEmpresasContratistasQuery>().Should().BeEmpty();
        cut.FindAll("[role=dialog]").Should().ContainSingle().Which.TextContent.Should().Contain("Editar fin y notas");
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
        var futura = _segunda with { FechaAlta = _hoy.AddDays(2) };
        _mediador.NombresPorParticipacion[futura.Id] = "Andamios del Ebro";
        var cut = await AbrirAsync([_primera, futura]);
        var contrato = _mediador.Contrato;
        cut.Find(Panel).TextContent.Should().Contain("Futura").And.NotContain("Retirar Participación");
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
        cut.FindAll(".cabecera-identidad-acciones button").Select(b => b.TextContent.Trim())
            .Should().NotContain("Editar fin y notas").And.NotContain("Editar fin contratado").And.NotContain("Editar notas");
        _mediador.Enviadas.OfType<ObtenerEmpresasContratistasQuery>().Should().BeEmpty();
    }

    private const string CampoNotas = "input[data-campo=notas-contrato]";
    private const string Cabecera = ".cabecera-identidad-acciones";

    private static string ValorNotas(IRenderedComponent<ContratoAccesoDetalle> cut) =>
        cut.FindComponents<CampoTexto>().Single(c => c.FindAll(CampoNotas).Count == 1).Instance.Valor;

    [Fact]
    public async Task El_cajon_de_fin_y_notas_y_la_confirmacion_conservan_sus_instancias_al_repintar()
    {
        var cut = await AbrirAsync([_primera]);
        var confirmacion = cut.FindComponents<DialogoConfirmacion>().Single(d => d.Instance.Titulo == "Eliminar contrato").Instance;
        await PulsarAsync(cut, "Editar fin y notas", Cabecera);
        var editor = cut.FindComponent<EditarFinYNotasContratoDrawer>().Instance;
        await cut.Find(CampoNotas).InputAsync(new ChangeEventArgs { Value = "Borrador" });

        cut.Render(p => p.Add(c => c.Id, _mediador.Contrato.Id));

        cut.FindComponent<EditarFinYNotasContratoDrawer>().Instance.Should().BeSameAs(editor);
        ValorNotas(cut).Should().Be("Borrador");
        cut.FindComponents<DialogoConfirmacion>().Should().ContainSingle(d => d.Instance == confirmacion);
        confirmacion.Visible.Should().BeFalse();
    }

    [Fact]
    public async Task Un_conflicto_de_edicion_tardio_no_recarga_la_invitacion_ni_reabre_el_borrador_al_volver_al_contrato()
    {
        const string invitacion = "[data-pieza=invitacion-alta]";
        const string enviar = "Enviar invitación al alta";
        _mediador.Invitacion = new(null, null, false, true, Habilitada: true);
        var cut = await AbrirAsync([_primera], notas: "Original");
        var inicial = _mediador.Contrato;
        await PulsarAsync(cut, "Editar fin y notas", Cabecera);
        await cut.Find(CampoNotas).InputAsync(new ChangeEventArgs { Value = "Borrador" });
        await PulsarAsync(cut, enviar, invitacion);
        cut.FindAll("[role=dialog]").Should().ContainSingle().Which.TextContent.Should().Contain("Editar fin y notas");

        var respuesta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Espera = (typeof(ActualizarContratoAccesoCommand), respuesta);
        _mediador.ResultadoEdicion = Result.Fallo(Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Conflicto"));
        var guardado = PulsarAsync(cut, "Guardar cambios", ".drawer-pie");
        try
        {
            cut.WaitForAssertion(() => cut.Find($"{CampoNotas}[disabled]"));
            _mediador.Contrato = inicial with { Id = Guid.NewGuid(), Version = Guid.NewGuid(), Notas = "Otra" };
            cut.Render(p => p.Add(c => c.Id, _mediador.Contrato.Id));
            cut.WaitForAssertion(() => cut.Find("[data-pieza=notas-contrato]").TextContent.Should().Be("Otra"));
            cut.FindAll("[role=dialog]").Should().BeEmpty();
            await PulsarAsync(cut, enviar, invitacion);
            await PulsarAsync(cut, "Editar fin y notas", Cabecera);
            cut.FindAll("[role=dialog]").Should().ContainSingle().Which.TextContent.Should().Contain(enviar);

            _mediador.Contrato = inicial;
            cut.Render(p => p.Add(c => c.Id, inicial.Id));
            cut.WaitForAssertion(() => cut.Find("[data-pieza=notas-contrato]").TextContent.Should().Be("Original"));
            cut.FindAll("[role=dialog]").Should().BeEmpty();
            await PulsarAsync(cut, enviar, invitacion);
        }
        finally
        {
            respuesta.SetResult();
            await guardado;
        }

        _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().HaveCount(3);
        cut.FindAll("[role=dialog]").Should().ContainSingle().Which.TextContent.Should().Contain(enviar);
        await PulsarAsync(cut, "Cancelar el envío", ".modal-pie");
        await PulsarAsync(cut, "Editar fin y notas", Cabecera);
        ValorNotas(cut).Should().Be("Original");
    }

    [Fact]
    public async Task Editar_fin_y_notas_envia_la_version_vista_y_relee_la_ficha_tras_guardar()
    {
        var cut = await AbrirAsync([_primera], notas: "Antes");
        var inicial = _mediador.Contrato;
        var fin = _hoy.AddDays(10);
        await PulsarAsync(cut, "Editar fin y notas", Cabecera);
        ValorNotas(cut).Should().Be("Antes");
        cut.Find(CampoNotas).GetAttribute("value").Should().Be("Antes");
        await FechaAsync(cut, fin);
        await cut.Find(CampoNotas).InputAsync(new ChangeEventArgs { Value = "Después" });
        _mediador.Contrato = inicial with { FechaFin = fin, Notas = "Después", Version = Guid.NewGuid() };
        await PulsarAsync(cut, "Guardar cambios", ".drawer-pie");

        _mediador.Enviadas.OfType<ActualizarContratoAccesoCommand>().Should().ContainSingle().Which
            .Should().Be(new ActualizarContratoAccesoCommand(inicial.Id, fin, CambioNotasContrato.Fijar("Después"), inicial.Version));
        _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().HaveCount(2);
        cut.FindAll(".drawer-pie").Should().BeEmpty();
        cut.Find("[data-pieza=notas-contrato]").TextContent.Should().Be("Después");
        cut.Find("[data-pieza=datos-contrato]").TextContent.Should().Contain(MascaraFecha.Formatear(inicial.FechaInicio))
            .And.Contain(MascaraFecha.Formatear(fin));
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar)]
    [InlineData(EstadoContratoAcceso.Suspendido)]
    public async Task Fuera_del_estado_Activo_solo_se_pueden_editar_las_notas_visibles(EstadoContratoAcceso estado)
    {
        var cut = await AbrirAsync([_primera], notas: "Antes", estado: estado);
        await PulsarAsync(cut, "Editar notas", Cabecera);
        cut.FindAll("input[data-campo-fecha]").Should().BeEmpty();
        await cut.Find(CampoNotas).InputAsync(new ChangeEventArgs { Value = string.Empty });
        await PulsarAsync(cut, "Guardar cambios", ".drawer-pie");

        var envio = _mediador.Enviadas.OfType<ActualizarContratoAccesoCommand>().Should().ContainSingle().Which;
        envio.FechaFin.Should().Be(_mediador.Contrato.FechaFin);
        envio.Notas.Should().Be(CambioNotasContrato.Fijar(null));
    }

    [Fact]
    public async Task El_fin_y_las_notas_quedan_bloqueados_con_los_valores_enviados_mientras_se_guarda()
    {
        var cut = await AbrirAsync([_primera, _segunda], notas: "Inicial");
        await PulsarAsync(cut, "Editar fin y notas", Cabecera);
        var editor = cut.FindComponent<EditarFinYNotasContratoDrawer>();
        var campoFin = editor.FindComponent<CampoFecha>().Instance;
        var campoNotas = editor.FindComponent<CampoTexto>().Instance;
        var fin = _segunda.FechaAlta.AddDays(-1);
        await FechaAsync(cut, fin);
        await cut.Find(CampoNotas).InputAsync(new ChangeEventArgs { Value = "Enviada" });
        editor.FindComponent<CampoFecha>().Instance.Should().BeSameAs(campoFin);
        editor.FindComponent<CampoTexto>().Instance.Should().BeSameAs(campoNotas);

        var respuesta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Espera = (typeof(ActualizarContratoAccesoCommand), respuesta);
        _mediador.ResultadoEdicion = Result.Fallo(ContratoAccesoErrores.FinAnteriorAUnaParticipacion);
        var guardado = PulsarAsync(cut, "Guardar cambios", ".drawer-pie");
        try
        {
            cut.WaitForAssertion(() =>
            {
                var envio = _mediador.Enviadas.OfType<ActualizarContratoAccesoCommand>().Should().ContainSingle().Which;
                envio.FechaFin.Should().Be(fin);
                envio.Notas.Should().Be(CambioNotasContrato.Fijar("Enviada"));
                editor.FindComponent<CampoFecha>().Instance.Should().NotBeSameAs(campoFin);
                editor.FindComponent<CampoTexto>().Instance.Should().NotBeSameAs(campoNotas);
                cut.Find("input[data-campo-fecha][disabled]").GetAttribute("value").Should().Be(MascaraFecha.Formatear(fin));
                cut.Find($"{CampoNotas}[disabled]").GetAttribute("value").Should().Be("Enviada");
            });

            // Pulsaciones que llegan después de salir la orden y antes de recibir la respuesta.
            await FechaAsync(cut, _hoy);
            await cut.Find(CampoNotas).InputAsync(new ChangeEventArgs { Value = "Tardía" });
        }
        finally
        {
            respuesta.SetResult();
            await guardado;
        }

        cut.Find("input[data-campo-fecha]:enabled").GetAttribute("value").Should().Be(MascaraFecha.Formatear(fin));
        cut.Find($"{CampoNotas}:enabled").GetAttribute("value").Should().Be("Enviada");
    }

    [Fact]
    public async Task Un_fin_ya_pasado_solo_avisa_si_se_cambia_a_otra_fecha_pasada()
    {
        const string aviso = "Al guardar esta fecha de fin, el contrato dejará de estar vigente.";
        var original = _hoy.AddDays(-2);
        var cut = await AbrirAsync([_primera], fin: original);
        await PulsarAsync(cut, "Editar fin y notas", Cabecera);
        cut.Find("[role=dialog]").TextContent.Should().NotContain(aviso);
        await cut.Find(CampoNotas).InputAsync(new ChangeEventArgs { Value = "Solo notas" });
        cut.Find("[role=dialog]").TextContent.Should().NotContain(aviso);

        await FechaAsync(cut, _hoy.AddDays(-1));
        cut.Find("[role=dialog]").TextContent.Should().Contain(aviso);
        await FechaAsync(cut, original);
        cut.Find("[role=dialog]").TextContent.Should().NotContain(aviso);
        await PulsarAsync(cut, "Guardar cambios", ".drawer-pie");
        _mediador.Enviadas.OfType<ActualizarContratoAccesoCommand>().Should().ContainSingle().Which.FechaFin.Should().Be(original);
    }

    [Fact]
    public async Task Un_fin_anterior_a_hoy_avisa_de_la_perdida_de_vigencia_sin_impedir_guardar()
    {
        const string aviso = "Al guardar esta fecha de fin, el contrato dejará de estar vigente.";
        var cut = await AbrirAsync([_primera]);
        await PulsarAsync(cut, "Editar fin y notas", Cabecera);
        await FechaAsync(cut, _hoy);
        cut.Find("[role=dialog]").TextContent.Should().NotContain(aviso);

        var ayer = _hoy.AddDays(-1);
        await FechaAsync(cut, ayer);
        cut.Find("[role=dialog]").TextContent.Should().Contain(aviso);
        await PulsarAsync(cut, "Guardar cambios", ".drawer-pie");
        _mediador.Enviadas.OfType<ActualizarContratoAccesoCommand>().Should().ContainSingle().Which.FechaFin.Should().Be(ayer);
    }

    [Theory]
    [InlineData(true, "Andamios")]
    [InlineData(false, "Empresa no disponible · Participación 2")]
    public async Task Un_fin_incompleto_no_se_envia_como_indefinido_y_el_rechazo_al_acortar_identifica_la_Participacion(
        bool nombreVisible, string rotulo)
    {
        if (nombreVisible) _mediador.NombresPorParticipacion[_segunda.Id] = "Andamios";
        var cut = await AbrirAsync([_primera, _segunda]);
        await PulsarAsync(cut, "Editar fin y notas", Cabecera);
        await cut.Find(CampoNotas).InputAsync(new ChangeEventArgs { Value = "Borrador" });
        await cut.Find("input[data-campo-fecha]").InputAsync(new ChangeEventArgs { Value = "12/0" });
        cut.Find(".drawer-pie button.boton-primario").HasAttribute("disabled").Should().BeTrue();

        _mediador.ResultadoEdicion = Result.Fallo(Error.Crear("ContratoAcceso.FechaFinInvalida", "Fecha no válida"));
        await FechaAsync(cut, _segunda.FechaAlta.AddDays(-1));
        await PulsarAsync(cut, "Guardar cambios", ".drawer-pie");
        cut.Find("[role=dialog]").TextContent.Should().Contain($"Participación de {rotulo}")
            .And.Contain(MascaraFecha.Formatear(_segunda.FechaAlta));
    }

    [Fact]
    public async Task La_nota_oculta_se_avisa_sin_campo_y_el_fin_se_envia_con_Conservar()
    {
        var cut = await AbrirAsync([_primera], notasVisibles: false);
        await PulsarAsync(cut, "Editar fin contratado", Cabecera);
        cut.Find("[role=dialog]").TextContent.Should().Contain("Las notas del contrato están ocultas para ti.");
        cut.FindAll(CampoNotas).Should().BeEmpty();
        await FechaAsync(cut, _hoy);
        await PulsarAsync(cut, "Guardar cambios", ".drawer-pie");

        var envio = _mediador.Enviadas.OfType<ActualizarContratoAccesoCommand>().Should().ContainSingle().Which;
        envio.FechaFin.Should().Be(_hoy);
        envio.Notas.Should().Be(CambioNotasContrato.Conservar);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tras_denegar_las_notas_se_descarta_el_borrador_y_se_reintenta_solo_el_fin(bool visiblesAlReleer)
    {
        var cut = await AbrirAsync([_primera], notas: "Inicial");
        await PulsarAsync(cut, "Editar fin y notas", Cabecera);
        await FechaAsync(cut, _hoy);
        await cut.Find(CampoNotas).InputAsync(new ChangeEventArgs { Value = "Borrador" });
        _mediador.ResultadoEdicion = Result.Fallo(ContratoAccesoErrores.NotasNoVisibles);
        _mediador.Contrato = _mediador.Contrato with
        {
            NotasVisibles = visiblesAlReleer,
            Notas = visiblesAlReleer ? "Nota releída" : null,
            Version = Guid.NewGuid()
        };
        await PulsarAsync(cut, "Guardar cambios", ".drawer-pie");

        cut.Find("[role=dialog]").TextContent.Should().Contain(
            "Al intentar guardar no tenías acceso a las notas. No se ha guardado ningún cambio.");
        cut.Markup.Should().NotContain("Borrador");
        if (visiblesAlReleer)
        {
            ValorNotas(cut).Should().Be("Nota releída");
            cut.Find(CampoNotas).GetAttribute("value").Should().Be("Nota releída");
        }
        else
            cut.FindAll(CampoNotas).Should().BeEmpty();

        _mediador.ResultadoEdicion = Result.Exito();
        await PulsarAsync(cut, "Guardar cambios", ".drawer-pie");
        var envios = _mediador.Enviadas.OfType<ActualizarContratoAccesoCommand>().ToArray();
        envios.Should().HaveCount(2);
        envios[0].Notas.Should().Be(CambioNotasContrato.Fijar("Borrador"));
        envios[1].Should().Be(new ActualizarContratoAccesoCommand(
            _mediador.Contrato.Id, _hoy, CambioNotasContrato.Conservar, _mediador.Contrato.Version));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_conflicto_conserva_lo_editado_y_el_reintento_usa_la_version_y_el_otro_campo_vigentes(bool editarNotas)
    {
        var cut = await AbrirAsync([_primera], notas: "Inicial");
        var inicial = _mediador.Contrato;
        await PulsarAsync(cut, "Editar fin y notas", Cabecera);
        if (editarNotas)
            await cut.Find(CampoNotas).InputAsync(new ChangeEventArgs { Value = "Borrador" });
        else
            await FechaAsync(cut, _hoy);

        _mediador.ResultadoEdicion = Result.Fallo(Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Conflicto"));
        _mediador.Contrato = inicial with { Version = Guid.NewGuid(), FechaFin = _hoy.AddDays(7), Notas = "Concurrente" };
        await PulsarAsync(cut, "Guardar cambios", ".drawer-pie");

        cut.Find("[role=dialog]").TextContent.Should().Contain("El contrato ha cambiado");
        ValorNotas(cut).Should().Be(editarNotas ? "Borrador" : "Concurrente");
        if (editarNotas)
            cut.Find("[role=dialog]").TextContent.Should().Contain("Notas guardadas en el contrato: Concurrente");
        else
            cut.Find(CampoNotas).GetAttribute("value").Should().Be("Concurrente");
        _mediador.ResultadoEdicion = Result.Exito();
        await PulsarAsync(cut, "Guardar cambios", ".drawer-pie");
        var envios = _mediador.Enviadas.OfType<ActualizarContratoAccesoCommand>().ToArray();
        envios.Should().HaveCount(2);
        envios[0].Version.Should().Be(inicial.Version);
        envios[1].Version.Should().Be(_mediador.Contrato.Version);
        envios[1].FechaFin.Should().Be(editarNotas ? _mediador.Contrato.FechaFin : _hoy);
        envios[1].Notas.Should().Be(editarNotas ? CambioNotasContrato.Fijar("Borrador") : CambioNotasContrato.Conservar);
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.Activo)]
    [InlineData(EstadoContratoAcceso.Suspendido)]
    public async Task Una_version_nueva_con_las_mismas_notas_conserva_la_pulsacion_pendiente(EstadoContratoAcceso estado)
    {
        var cut = await AbrirAsync([_primera], notas: "Inicial");
        await PulsarAsync(cut, "Editar fin y notas", Cabecera);
        var editor = cut.FindComponent<EditarFinYNotasContratoDrawer>();
        var campoNotas = editor.FindComponent<CampoTexto>().Instance;
        var pulsacion = cut.Find(CampoNotas).InputAsync(new ChangeEventArgs { Value = "Inicial!" });
        _mediador.Contrato = _mediador.Contrato with { Version = Guid.NewGuid(), Estado = estado };
        editor.Render(p => p.Add(c => c.Contrato, _mediador.Contrato));
        editor.FindComponents<CampoFecha>().Should().HaveCount(estado == EstadoContratoAcceso.Activo ? 1 : 0);
        editor.FindComponent<CampoTexto>().Instance.Should().BeSameAs(campoNotas);
        await cut.Find(CampoNotas).BlurAsync(new FocusEventArgs());
        await pulsacion;

        ValorNotas(cut).Should().Be("Inicial!");
        await PulsarAsync(cut, "Guardar cambios", ".drawer-pie");
        var envio = _mediador.Enviadas.OfType<ActualizarContratoAccesoCommand>().Should().ContainSingle().Which;
        envio.Version.Should().Be(_mediador.Contrato.Version);
        envio.Notas.Should().Be(CambioNotasContrato.Fijar("Inicial!"));
    }

    [Fact]
    public async Task Sin_version_nueva_se_bloquea_guardar_y_al_recargar_sin_visibilidad_se_retira_el_campo()
    {
        var cut = await AbrirAsync([_primera]);
        await PulsarAsync(cut, "Editar fin y notas", Cabecera);
        await FechaAsync(cut, _hoy);
        await cut.Find(CampoNotas).InputAsync(new ChangeEventArgs { Value = "Borrador" });
        _mediador.ResultadoEdicion = Result.Fallo(Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Conflicto"));
        await PulsarAsync(cut, "Guardar cambios", ".drawer-pie");
        cut.Find(".drawer-pie button.boton-primario").HasAttribute("disabled").Should().BeTrue();

        _mediador.Contrato = _mediador.Contrato with { Version = Guid.NewGuid(), NotasVisibles = false };
        await PulsarAsync(cut, "Recargar contrato", "[role=dialog]");
        cut.FindAll(CampoNotas).Should().BeEmpty();
        cut.Markup.Should().NotContain("Borrador");
        _mediador.ResultadoEdicion = Result.Exito();
        await PulsarAsync(cut, "Guardar cambios", ".drawer-pie");
        _mediador.Enviadas.OfType<ActualizarContratoAccesoCommand>().Last().Notas.Should().Be(CambioNotasContrato.Conservar);
    }

    [Fact]
    public async Task Al_cerrarse_el_contrato_durante_la_edicion_se_retiran_el_editor_y_su_accion()
    {
        var cut = await AbrirAsync([_primera]);
        await PulsarAsync(cut, "Editar fin y notas", Cabecera);
        await FechaAsync(cut, _hoy);
        _mediador.ResultadoEdicion = Result.Fallo(Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Conflicto"));
        _mediador.Contrato = _mediador.Contrato with
        {
            Estado = EstadoContratoAcceso.Finalizado,
            EstaAbierto = false,
            FechaCierreReal = _hoy,
            Version = Guid.NewGuid()
        };
        await PulsarAsync(cut, "Guardar cambios", ".drawer-pie");

        cut.FindAll(".drawer-pie").Should().BeEmpty();
        cut.Markup.Should().NotContain("Editar fin y notas").And.NotContain("Cancelar contrato");
        _mediador.Enviadas.OfType<ActualizarContratoAccesoCommand>().Should().ContainSingle();
    }

    private sealed class Antifalsificacion : AntiforgeryStateProvider
    {
        public override AntiforgeryRequestToken? GetAntiforgeryToken() => null;
    }

    private sealed class Mediador : IMediator, ICurrentUserService
    {
        public ContratoAccesoDto Contrato { get; set; } = default!;
        public EstadoInvitacionAltaTecDto? Invitacion { get; set; }
        public Dictionary<Guid, string> NombresPorParticipacion { get; } = [];
        public bool SinDatos { get; set; }
        public (Type Peticion, TaskCompletionSource Fin)? Espera { get; set; }
        public IReadOnlyList<EmpresaContratistaOpcionDto> Opciones { get; set; } = [];
        public Result ResultadoSalida { get; set; } = Result.Exito();
        public Result ResultadoEdicion { get; set; } = Result.Exito();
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
                ObtenerEstadoInvitacionAltaTecQuery => Invitacion,
                ObtenerAsignacionesContratoAccesoQuery => Array.Empty<AsignacionContratoAccesoDto>(),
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
                ActualizarContratoAccesoCommand => ResultadoEdicion,
                AnularParticipacionContratoAccesoCommand or RetirarParticipacionContratoAccesoCommand => ResultadoSalida,
                _ => throw new NotSupportedException(request.GetType().Name),
            };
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
