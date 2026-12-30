using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Application.Inbound.CatalogoBase.Queries;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActividadesContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActualizarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnadirParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnularParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CerrarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.FijarCondicionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RenovarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RetirarParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerActividadContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosReferenciaVinculo;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEmpresasContratistas;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEstadoInvitacionAltaTec;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRequisitosNoAplicaContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRespaldosNoAplicaContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerTiposDocumentoParaIncluir;
using CaeManager.Application.Tenants.Queries.ObtenerPerfilVocabularioActual;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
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

public sealed partial class PanelParticipacionesContratoTests : BunitContext
{
    private const string Panel = "[data-pieza=participaciones-contrato]";
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();
    private readonly ParticipacionContratoAccesoDto _primera =
        new(Guid.NewGuid(), Guid.NewGuid(), EstadoParticipacionContrato.Activa, DiaDeNegocio.Hoy().AddDays(-20), null);
    private readonly ParticipacionContratoAccesoDto _segunda =
        new(Guid.NewGuid(), Guid.NewGuid(), EstadoParticipacionContrato.Activa, DiaDeNegocio.Hoy().AddDays(-5), null);
    private readonly Mediador _mediador = new();
    private int _inicioParticipaciones;

    private IEnumerable<ObtenerRequisitosNoAplicaContratoQuery> LecturasDesdeParticipaciones() =>
        _mediador.Enviadas.Skip(_inicioParticipaciones).OfType<ObtenerRequisitosNoAplicaContratoQuery>();

    private async Task<IRenderedComponent<ContratoAccesoDetalle>> AbrirAsync(
        ParticipacionContratoAccesoDto[] filas, string rol = Roles.GestorCae, bool abierto = true, bool vinculado = false,
        bool notasVisibles = true, string? notas = null, EstadoContratoAcceso estado = EstadoContratoAcceso.Activo,
        DateOnly? fin = null, IReadOnlyList<ActividadContratoDto>? actividades = null, Guid? contratoGeneral = null)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.ConRolDeEscritura(rol);
        _mediador.Rol = rol;
        Services.AddLocalization();
        Services.AddSingleton<IMediator>(_mediador);
        Services.AddScoped<ToastService>();
        Services.AddSingleton(TimeProvider.System);
        Services.AddScoped<ITenantActual>(_ => new SeleccionEmpresaGestionadaDePrueba());
        Services.AddSingleton<ICurrentUserService>(_mediador);
        Services.AddScoped<ResolutorContratosAcceso>();
        Services.AddSingleton<CaeManager.Web.Components.Layout.ILineaInboundVigente>(new LineaContratosDePrueba());
        Services.AddScoped<IActividadDeContratoAcceso, ActividadDeContratoAccesoConBackend>();
        Services.AddSingleton<AntiforgeryStateProvider>(new Antifalsificacion());

        _mediador.Contrato = new ContratoAccesoDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), _primera.EmpresaContratistaId,
            _primera.FechaAlta, fin, abierto ? null : _hoy, abierto, abierto && (fin is null || fin >= _hoy),
            notasVisibles ? notas : null, Guid.NewGuid(),
            abierto ? estado : EstadoContratoAcceso.Finalizado, null, null, null, null, null, null, filas, Vinculado: vinculado)
        { NotasVisibles = notasVisibles, Actividades = actividades, ContratoGeneralId = contratoGeneral };
        _mediador.NombresPorParticipacion[_primera.Id] = "Montajes";
        _mediador.Opciones = [
            new(_primera.EmpresaContratistaId, "Montajes", "B12345674"),
            new(_segunda.EmpresaContratistaId, "Andamios", "B10380186"),
            new(_mediador.Contrato.ClienteEmpresarialId, "Logística", null),
        ];

        var cut = Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, _mediador.Contrato.Id));
        cut.WaitForAssertion(() => cut.FindAll("[role=tab]").Should().ContainSingle(t => t.TextContent.Contains("Participaciones")));
        // La ficha lee los requisitos para el aviso de «Aptos hoy» antes de entrar en Participaciones.
        // Comprobamos esa lectura aparte para detectar cualquier consulta posterior del historial sin permiso.
        _inicioParticipaciones = _mediador.Enviadas.Count;
        var aviso = _mediador.Enviadas.Take(_inicioParticipaciones).OfType<ObtenerRequisitosNoAplicaContratoQuery>();
        if (abierto) aviso.Should().ContainSingle().Which.ContratoAccesoId.Should().Be(_mediador.Contrato.Id);
        else aviso.Should().BeEmpty();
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
        cut.FindAll("input[name=requisitos-reingreso]").Should().BeEmpty();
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
    public async Task Mientras_se_envia_el_alta_la_Empresa_contratista_y_la_fecha_no_se_pueden_cambiar()
    {
        var cut = await AbrirAsync([_primera]);
        await PulsarAsync(cut, "Añadir Participación");
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = _segunda.EmpresaContratistaId.ToString() });
        await FechaAsync(cut, _segunda.FechaAlta);
        var envio = new TaskCompletionSource();
        _mediador.Espera = (typeof(AnadirParticipacionContratoAccesoCommand), envio);

        var pulsado = PulsarAsync(cut, "Añadir Participación", ".modal-pie");
        try
        {
            cut.WaitForAssertion(() =>
            {
                cut.Find("select").HasAttribute("disabled").Should().BeTrue();
                cut.Find("input[data-campo-fecha]").HasAttribute("disabled").Should().BeTrue();
            });
        }
        finally
        {
            envio.SetResult();
            await pulsado;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_rechazo_tras_releer_o_cambiar_de_pestana_conserva_el_aviso_de_la_misma_ficha(bool cambiarPestana)
    {
        var cut = await AbrirAsync([_primera, _segunda]);
        await PulsarAsync(cut, "Retirar Participación", $"{Panel} tbody tr:first-child");
        _mediador.ResultadoSalida = Result.Fallo(Error.Crear("Prueba.Rechazo", "La retirada no es posible."));
        _mediador.Espera = (typeof(RetirarParticipacionContratoAccesoCommand), new TaskCompletionSource());
        var pulsado = PulsarAsync(cut, "Retirar Participación", ".modal-pie");
        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<RetirarParticipacionContratoAccesoCommand>().Should().ContainSingle());
        if (cambiarPestana) await VerPestanaAsync(cut, "Trabajadores");
        else Releer(cut);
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
    public async Task La_eleccion_no_se_presupone_ni_se_arrastra_al_cambiar_de_Empresa_contratista()
    {
        var anulada = _segunda with { Estado = EstadoParticipacionContrato.Anulada, FechaAlta = _hoy.AddDays(3) };
        var cut = await AbrirAsync([_primera, anulada]);
        await PulsarAsync(cut, "Añadir Participación");
        var empresa = anulada.EmpresaContratistaId.ToString();
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = empresa });
        const string opciones = "input[name=requisitos-reingreso]";
        cut.FindAll(opciones).Should().HaveCount(3);
        cut.FindAll($"{opciones}:checked").Should().BeEmpty();
        cut.FindAll($"{opciones}:disabled").Should().BeEmpty();
        cut.Find("fieldset.campo").TextContent.Should().Contain("vigencia original").And.Contain("Rechazar todos").And.Contain("desde cero")
            .And.Contain("hasta que se valide la nueva documentación").And.Contain("pendientes hasta que se valide")
            .And.NotContain("pendientes de subir").And.Contain("se suban y validen después").And.Contain("«No apto» vigente").And.NotContain("no disponible");

        await cut.Find($"{opciones}[value=Conservar]").ChangeAsync(new ChangeEventArgs { Value = "Conservar" });
        cut.FindAll($"{opciones}:checked").Should().ContainSingle();
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = string.Empty });
        cut.FindAll(opciones).Should().BeEmpty();
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = empresa });
        cut.FindAll($"{opciones}:checked").Should().BeEmpty();
        await FechaAsync(cut, _hoy);
        await PulsarAsync(cut, "Añadir Participación", ".modal-pie");

        _mediador.Enviadas.OfType<AnadirParticipacionContratoAccesoCommand>().Should().BeEmpty();
        cut.Find(".campo-mensaje-error").TextContent.Should().Contain("Elige qué hacer");
    }

    [Theory]
    [InlineData(TratamientoRequisitosReingreso.Conservar)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar)]
    public async Task El_reingreso_exige_un_alta_posterior_a_la_ultima_retirada(TratamientoRequisitosReingreso tratamiento)
    {
        var retirada = _segunda with { Estado = EstadoParticipacionContrato.Retirada, FechaRetirada = _hoy.AddDays(-2) };
        var cut = await AbrirAsync([_primera, retirada]);
        await PulsarAsync(cut, "Añadir Participación");
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = retirada.EmpresaContratistaId.ToString() });
        await cut.Find($"input[name=requisitos-reingreso][value={tratamiento}]").ChangeAsync(new ChangeEventArgs { Value = tratamiento.ToString() });
        await FechaAsync(cut, _hoy.AddDays(-2));
        await PulsarAsync(cut, "Añadir Participación", ".modal-pie");
        _mediador.Enviadas.OfType<AnadirParticipacionContratoAccesoCommand>().Should().BeEmpty();

        await FechaAsync(cut, _hoy.AddDays(-1));
        await PulsarAsync(cut, "Añadir Participación", ".modal-pie");
        _mediador.Enviadas.OfType<AnadirParticipacionContratoAccesoCommand>().Should().ContainSingle()
            .Which.Should().Be(new AnadirParticipacionContratoAccesoCommand(_mediador.Contrato.Id, retirada.EmpresaContratistaId,
                _hoy.AddDays(-1), _mediador.Contrato.Version, tratamiento));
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

    [Theory]
    [InlineData(1, 1, false, "Dentro ahora: 1. Quien esté dentro podrá registrar la salida")]
    [InlineData(4, 2, false, "Asignados que hoy dejarán de poder entrar por este contrato, aunque los gestione otra Empresa contratista: 4. Dentro ahora: 2.")]
    [InlineData(0, 0, false, "No consta ningún Trabajador que pierda el acceso por este contrato.")]
    [InlineData(null, 0, false, "No se ha podido calcular a cuántos Trabajadores afecta.")]
    [InlineData(4, 2, true, "No se ha podido calcular a cuántos Trabajadores afecta.")]
    public async Task El_dialogo_de_retirada_dice_a_cuantos_deja_sin_acceso_y_no_impide_confirmar(int? sinAcceso, int dentro, bool falla, string texto)
    {
        var cut = await AbrirAsync([_primera, _segunda]);
        _mediador.Efecto = sinAcceso is { } n ? new(n, dentro) : null;
        _mediador.FalloEfecto = falla;

        await PulsarAsync(cut, "Retirar Participación", $"{Panel} tbody tr:first-child");

        cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should().Contain(texto));
        cut.Find("[role=dialog]").TextContent.Should().Contain("El acceso se corta al confirmar y no se puede deshacer")
            .And.Contain("al día siguiente de la fecha de retirada");
        _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Where(q => q.ParticipacionARetirar != null)
            .Should().ContainSingle().Which.Should().Be(
                new ObtenerContratoAccesoPorIdQuery(_mediador.Contrato.Id) { ParticipacionARetirar = _primera.Id });
        await PulsarAsync(cut, "Retirar Participación", ".modal-pie");
        _mediador.Enviadas.OfType<RetirarParticipacionContratoAccesoCommand>().Should().ContainSingle();
    }

    [Fact]
    public async Task El_recuento_no_retrasa_la_retirada_y_se_abandona_si_la_ficha_se_relee()
    {
        var cut = await AbrirAsync([_primera, _segunda]);
        var lectura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Efecto = new(4, 2);
        _mediador.EsperaRecuento = lectura;
        await PulsarAsync(cut, "Retirar Participación", $"{Panel} tbody tr:first-child");
        cut.Find("[role=dialog]").TextContent.Should().Contain("Calculando a cuántos Trabajadores afecta.");

        Releer(cut);
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        lectura.SetResult();
        cut.FindAll("[role=dialog]").Should().BeEmpty("lo que llega tarde no reabre nada");

        lectura = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.EsperaRecuento = lectura;
        await PulsarAsync(cut, "Retirar Participación", $"{Panel} tbody tr:first-child");
        _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Where(q => q.ParticipacionARetirar != null)
            .Should().HaveCount(2);
        var confirmada = PulsarAsync(cut, "Retirar Participación", ".modal-pie");
        _mediador.Enviadas.OfType<RetirarParticipacionContratoAccesoCommand>().Should().BeEmpty("dos operaciones no coinciden en el circuito");
        lectura.SetResult();
        await confirmada;
        _mediador.Enviadas.OfType<RetirarParticipacionContratoAccesoCommand>().Should().ContainSingle();
    }

    [Fact]
    public async Task Si_cambia_la_ficha_mientras_se_cancela_el_recuento_no_se_retira_con_la_version_nueva()
    {
        var cut = await AbrirAsync([_primera, _segunda]);
        var lectura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.EsperaRecuento = lectura;
        await PulsarAsync(cut, "Retirar Participación", $"{Panel} tbody tr:first-child");
        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>()
            .Should().Contain(q => q.ParticipacionARetirar == _primera.Id));
        var confirmacion = PulsarAsync(cut, "Retirar Participación", ".modal-pie");
        Releer(cut);
        lectura.SetResult();
        await confirmacion;
        _mediador.Enviadas.OfType<RetirarParticipacionContratoAccesoCommand>().Should().BeEmpty();
        cut.FindAll("[role=dialog]").Should().BeEmpty();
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cambiar_el_fin_de_un_contrato_general_avisa_de_que_vale_para_todas_sus_Empresas_contratistas(bool general)
    {
        var cut = await AbrirAsync([_primera], contratoGeneral: general ? Guid.NewGuid() : null);
        await PulsarAsync(cut, "Editar fin y notas", Cabecera);

        cut.FindAll("[role=dialog] [data-pieza=aviso-contrato-general]").Select(a => a.TextContent).Should().Equal(
            general ? new[] { "El fin del contrato general debe respetar los periodos propios de todas las Empresas contratistas." } : Array.Empty<string>());

        // La Participación que impide acortar es de otra Empresa contratista del contrato general: aquí no se ve ninguna que choque.
        _mediador.ResultadoEdicion = Result.Fallo(ContratoAccesoErrores.FinAnteriorAUnaParticipacion);
        await FechaAsync(cut, _primera.FechaAlta);
        await PulsarAsync(cut, "Guardar cambios", ".drawer-pie");

        var texto = cut.Find("[role=dialog]").TextContent;
        if (general)
            texto.Should().Contain("otra de sus Empresas contratistas tiene una Participación");
        else
            texto.Should().NotContain("otra de sus Empresas contratistas");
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

    private const string Historial = "[data-pieza=historial-cumplimiento]";

    [Fact]
    public async Task El_conflicto_que_acorta_el_contrato_hasta_ayer_retira_el_apto_de_hoy_del_historial()
    {
        _mediador.PermiteHistorial = true;
        _mediador.LeerHistorial = () => new(EstadoAptitudInbound.Apto, null, null);
        var cut = await AbrirAsync([_primera], notas: "Inicial");
        await PulsarAsync(cut, "Abrir consulta del historial", Historial);
        await cut.FindAll($"{Historial} select")[2].ChangeAsync(new ChangeEventArgs { Value = _mediador.Tipo.ToString() });
        await PulsarAsync(cut, "Consultar cumplimiento", Historial);
        cut.Find($"{Historial} [role=status]").TextContent.Should().Contain("Apto");

        await PulsarAsync(cut, "Editar fin y notas", Cabecera);
        await cut.Find(CampoNotas).InputAsync(new ChangeEventArgs { Value = "Borrador" });
        var ayer = _hoy.AddDays(-1);
        _mediador.ResultadoEdicion = Result.Fallo(Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Conflicto"));
        _mediador.Contrato = _mediador.Contrato with { Version = Guid.NewGuid(), FechaFin = ayer, VigenteHoy = false };
        await PulsarAsync(cut, "Guardar cambios", ".drawer-pie");

        cut.Find("[data-pieza=datos-contrato]").TextContent.Should().Contain(MascaraFecha.Formatear(ayer));
        cut.FindAll($"{Historial} select").Should().NotBeEmpty();
        cut.FindAll($"{Historial} [role=status]").Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_ambito_del_Tenant_entero_no_se_ofrece_historial_ni_se_leen_tipos_o_estados()
    {
        var cut = await AbrirAsync([_primera]);
        _mediador.Enviadas.OfType<PuedeConsultarHistorialContratoQuery>().Should().ContainSingle()
            .Which.ContratoAccesoId.Should().Be(_mediador.Contrato.Id);
        cut.FindAll(Historial).Should().BeEmpty();
        LecturasDesdeParticipaciones().Should().BeEmpty();
        _mediador.Enviadas.Skip(_inicioParticipaciones).OfType<ObtenerTiposDocumentoParaIncluirQuery>().Should().BeEmpty();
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
        LecturasDesdeParticipaciones().Should().BeEmpty();
        _mediador.Enviadas.Skip(_inicioParticipaciones).OfType<ObtenerTiposDocumentoParaIncluirQuery>().Should().BeEmpty();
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
        cut.WaitForAssertion(() => LecturasDesdeParticipaciones().Should().ContainSingle());

        var otro = _mediador.Contrato with { Id = Guid.NewGuid(), Participaciones = [_segunda] };
        cut.FindComponent<HistorialCumplimientoContrato>().Render(p => p.Add(c => c.Contrato, otro));
        lectura.SetResult();
        await apertura;
        cut.WaitForAssertion(() => cut.Find(Historial).TextContent.Should().Contain("Abrir consulta del historial"));
        cut.FindAll($"{Historial} select").Should().BeEmpty();
        await PulsarAsync(cut, "Abrir consulta del historial", Historial);
        LecturasDesdeParticipaciones().Select(q => q.ContratoAccesoId)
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
        cut.WaitForAssertion(() => cut.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("Trabajadores"));
        await VerPestanaAsync(cut, "Participaciones");
        cut.WaitForAssertion(() => cut.Find(Historial).TextContent.Should().Contain("Abrir consulta del historial"));
        _mediador.Enviadas.OfType<PuedeConsultarHistorialContratoQuery>().Select(q => q.ContratoAccesoId)
            .Should().Equal(anterior, _mediador.Contrato.Id);
        cut.FindAll($"{Historial} [role=status]").Should().BeEmpty();
    }

    private void CambiarDeContrato(IRenderedComponent<ContratoAccesoDetalle> cut, bool volver)
    {
        var inicial = _mediador.Contrato;
        _mediador.Contrato = inicial with { Id = Guid.NewGuid(), EmpresaContratistaId = _segunda.EmpresaContratistaId, Participaciones = [_segunda] };
        _mediador.EmpresaNombre = "Andamios";
        cut.Render(p => p.Add(c => c.Id, _mediador.Contrato.Id));
        cut.WaitForAssertion(() => cut.FindComponent<EditarCondicionesContratoDrawer>().Instance.Contrato.Id.Should().Be(_mediador.Contrato.Id));
        if (!volver) return;

        _mediador.Contrato = inicial;
        _mediador.EmpresaNombre = "Montajes";
        cut.Render(p => p.Add(c => c.Id, inicial.Id));
        cut.WaitForAssertion(() => cut.FindComponent<EditarCondicionesContratoDrawer>().Instance.Contrato.Id.Should().Be(inicial.Id));
    }

    [Theory]
    [InlineData("Actividades", false, "éxito", "Se han actualizado las Actividades del contrato.")]
    [InlineData("Actividades", true, "éxito", "Se han actualizado las Actividades del contrato.")]
    [InlineData("Actividades", false, "conflicto", "La Actividad ha cambiado. Tus cambios no se han guardado. Vuelve a abrir la ficha del contrato e inténtalo de nuevo.")]
    [InlineData("Actividades", false, "excepción", "No se pudo completar la acción. Inténtalo de nuevo.")]
    [InlineData("Participaciones", false, "rechazo", "La retirada no es posible.")]
    [InlineData("Participaciones", true, "éxito", "Se ha actualizado la Participación.")]
    public async Task La_retirada_pendiente_identifica_el_contrato_de_origen_sin_tocar_la_ficha_actual(
        string pestana, bool volver, string resultado, string mensaje)
    {
        var cut = await AbrirAsync([_primera, _segunda], actividades: [Fila(-2)]);
        var contratoDeOrigen = _mediador.Contrato.Id;
        var actividad = pestana == "Actividades";
        var comando = actividad ? typeof(QuitarActividadContratoCommand) : typeof(RetirarParticipacionContratoAccesoCommand);
        var boton = actividad ? Retirada : "Retirar Participación";
        if (actividad) await VerPestanaAsync(cut, pestana);
        await PulsarAsync(cut, boton, actividad ? Actividades : $"{Panel} tbody tr:first-child");
        if (actividad) await cut.Find(Motivo).InputAsync(new ChangeEventArgs { Value = "Fin del montaje" });
        if (resultado == "conflicto") _mediador.ResultadoSalida = Result.Fallo(ConcurrenciaOptimista.Conflicto("esta Actividad del contrato"));
        if (resultado == "rechazo") _mediador.ResultadoSalida = Result.Fallo(Error.Crear("Prueba.Rechazo", "La retirada no es posible."));
        var orden = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Espera = (comando, orden);
        var envio = PulsarAsync(cut, boton, ".modal-pie");
        try
        {
            cut.WaitForAssertion(() => _mediador.Enviadas.Should().ContainSingle(p => p.GetType() == comando));
            CambiarDeContrato(cut, volver);
            await VerPestanaAsync(cut, pestana);
            await PulsarAsync(cut, "Finalizar", Cabecera);
        }
        finally
        {
            if (resultado == "excepción") orden.TrySetException(new InvalidOperationException());
            else orden.TrySetResult();
            await envio;
        }

        var aviso = Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Which;
        aviso.Mensaje.Should().Be($"Contrato con Montajes — {mensaje}");
        aviso.Tono.Should().Be(resultado == "éxito" ? TonoToast.Exito : TonoToast.Error);
        cut.FindAll("[role=dialog]").Should().ContainSingle().Which.TextContent.Should().Contain("Finalizar contrato");
        cut.FindAll(actividad ? Actividades : Panel).Should().ContainSingle();
        var consultas = _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().ToArray();
        consultas.Where(q => q.ParticipacionARetirar is null).Should().HaveCount(volver ? 3 : 2)
            .And.OnlyContain(q => q.IncluirActividades);
        var previas = consultas.Where(q => q.ParticipacionARetirar is not null);
        if (actividad)
            previas.Should().BeEmpty();
        else
        {
            var previa = previas.Should().ContainSingle().Which;
            previa.Should().Be(new ObtenerContratoAccesoPorIdQuery(contratoDeOrigen) { ParticipacionARetirar = _primera.Id });
            consultas[1].Should().BeSameAs(previa, "la vista previa se pidió antes de cambiar de contrato");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Los_eventos_de_la_visita_anterior_no_releen_ni_cambian_la_pestana_el_resultado_o_la_Participacion(bool volver)
    {
        var cut = await AbrirAsync([_primera, _segunda], vinculado: true, actividades: []);
        var id = _mediador.Contrato.Id;
        var participaciones = cut.FindComponent<PanelParticipacionesContrato>().Instance.AlActualizar;
        var elegir = cut.FindComponent<HistorialCumplimientoContrato>().Instance.AlElegirParticipacion;
        await VerPestanaAsync(cut, "Trabajadores");
        var asignaciones = cut.FindComponent<PanelAsignacionesContrato>().Instance;
        await VerPestanaAsync(cut, "Actividades");
        var actividades = cut.FindComponent<PanelActividadesContrato>().Instance;

        CambiarDeContrato(cut, volver);
        await VerPestanaAsync(cut, "Actividades");
        await cut.InvokeAsync(() => actividades.AlActualizar.InvokeAsync(id));
        await cut.InvokeAsync(() => actividades.AlReleer.InvokeAsync(id));
        cut.FindAll(Actividades).Should().ContainSingle();
        await VerPestanaAsync(cut, "Trabajadores");
        await cut.InvokeAsync(() => asignaciones.Actualizar.InvokeAsync(id));
        await cut.InvokeAsync(() => asignaciones.AlDecidir.InvokeAsync(new ResultadoAsignaciones(id, ["Anterior"], [], BloqueoDecision.Ninguno, null)));
        cut.FindComponent<PanelAsignacionesContrato>().Instance.Resultado.Should().BeNull();
        await VerPestanaAsync(cut, "Participaciones");
        await cut.InvokeAsync(() => participaciones.InvokeAsync(id));
        await cut.InvokeAsync(() => elegir.InvokeAsync(_segunda.Id));
        cut.FindComponent<HistorialCumplimientoContrato>().Instance.ParticipacionInicial.Should().BeNull();
        _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().HaveCount(volver ? 3 : 2);
    }

    [Fact]
    public async Task La_visita_actual_descarta_el_Id_ajeno_antes_de_cambiar_de_pestana_o_publicar_una_decision()
    {
        var cut = await VerActividadesAsync([]);
        var ajeno = Guid.NewGuid();
        var actividades = cut.FindComponent<PanelActividadesContrato>().Instance;
        await cut.InvokeAsync(() => actividades.AlActualizar.InvokeAsync(ajeno));
        cut.FindAll(Actividades).Should().ContainSingle();
        await VerPestanaAsync(cut, "Trabajadores");
        var asignaciones = cut.FindComponent<PanelAsignacionesContrato>().Instance;
        await cut.InvokeAsync(() => asignaciones.Actualizar.InvokeAsync(ajeno));
        await cut.InvokeAsync(() => asignaciones.AlDecidir.InvokeAsync(new ResultadoAsignaciones(ajeno, ["Ajeno"], [], BloqueoDecision.Ninguno, null)));
        cut.FindComponent<PanelAsignacionesContrato>().Instance.Resultado.Should().BeNull();
        _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().ContainSingle();
    }

    [Fact]
    public async Task Una_segunda_confirmacion_mientras_se_finaliza_no_repite_el_comando()
    {
        var cut = await AbrirAsync([_primera]);
        await PulsarAsync(cut, "Finalizar", Cabecera);
        var confirmar = cut.FindComponents<DialogoConfirmacion>().Single(d => d.Instance.Visible).Instance.OnConfirmar;
        var orden = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Espera = (typeof(CerrarContratoAccesoCommand), orden);
        var envio = PulsarAsync(cut, "Finalizar", ".modal-pie");
        try
        {
            cut.WaitForAssertion(() => _mediador.Enviadas.OfType<CerrarContratoAccesoCommand>().Should().ContainSingle());
            _mediador.Espera = null;
            // Se entrega la segunda confirmación directamente para probar la guarda de la ficha, además de la del botón.
            await cut.InvokeAsync(() => confirmar.InvokeAsync());
        }
        finally
        {
            orden.TrySetResult();
            await envio;
        }
        _mediador.Enviadas.OfType<CerrarContratoAccesoCommand>().Should().ContainSingle();
    }

    [Theory]
    [InlineData("Editar", false)]
    [InlineData("Editar", true)]
    [InlineData("Editar fin y notas", false)]
    [InlineData("Editar fin y notas", true)]
    [InlineData("Finalizar", false)]
    [InlineData("Finalizar", true)]
    [InlineData("Renovar", false)]
    [InlineData("Renovar", true)]
    [InlineData("Vincular contrato", false)]
    [InlineData("Vincular contrato", true)]
    public async Task Cambiar_de_contrato_desmonta_el_dialogo_y_la_respuesta_anterior_no_cierra_el_nuevo(string accion, bool volver)
    {
        var cut = await AbrirAsync([_primera], fin: _hoy.AddDays(5));
        var inicial = _mediador.Contrato;
        var (comando, boton, zona) = accion switch
        {
            "Editar" => (typeof(FijarCondicionesContratoAccesoCommand), "Guardar", ".drawer-pie"),
            "Editar fin y notas" => (typeof(ActualizarContratoAccesoCommand), "Guardar cambios", ".drawer-pie"),
            "Finalizar" => (typeof(CerrarContratoAccesoCommand), "Finalizar", ".modal-pie"),
            "Renovar" => (typeof(RenovarContratoAccesoCommand), "Renovar", ".modal-pie"),
            "Vincular contrato" => (typeof(VincularTenantContratistaCommand), "Vincular contrato", ".modal-pie"),
            _ => throw new ArgumentOutOfRangeException(nameof(accion)),
        };
        await PulsarAsync(cut, accion, Cabecera);
        var condiciones = cut.FindComponent<EditarCondicionesContratoDrawer>().Instance;
        if (accion is "Editar fin y notas" or "Renovar")
            await FechaAsync(cut, _hoy.AddDays(10));

        var respuesta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Espera = (comando, respuesta);
        var envio = PulsarAsync(cut, boton, zona);
        try
        {
            cut.WaitForAssertion(() => _mediador.Enviadas.Should().ContainSingle(p => p.GetType() == comando));
            _mediador.Contrato = inicial with { Id = Guid.NewGuid() };
            cut.Render(p => p.Add(c => c.Id, _mediador.Contrato.Id));
            cut.WaitForAssertion(() => cut.FindComponent<EditarCondicionesContratoDrawer>().Instance.Should().NotBeSameAs(condiciones));
            cut.FindComponents<EditarFinYNotasContratoDrawer>().Should().BeEmpty();
            cut.FindAll("[role=dialog]").Should().BeEmpty();
            if (volver)
            {
                _mediador.Contrato = inicial;
                cut.Render(p => p.Add(c => c.Id, inicial.Id));
                cut.WaitForAssertion(() => cut.FindComponent<EditarCondicionesContratoDrawer>().Instance.Contrato.Id.Should().Be(inicial.Id));
            }
            await PulsarAsync(cut, accion, Cabecera);
            cut.FindAll("[role=dialog]").Should().ContainSingle();
        }
        finally
        {
            respuesta.TrySetResult();
            await envio;
        }

        cut.FindAll("[role=dialog]").Should().ContainSingle();
        _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().HaveCount(volver ? 3 : 2);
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
        cut.WaitForAssertion(() => LecturasDesdeParticipaciones().Should().ContainSingle());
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
        cut.Find(Historial).TextContent.Should().Contain("contrato completo").And.Contain("no se recalcula").And.Contain("se anota el día en que se procesa, salvo en los requisitos que revelan datos de salud")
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
        public EstadoInvitacionAltaTecDto? Invitacion { get; set; }
        public string EmpresaNombre { get; set; } = "Montajes";
        public Dictionary<Guid, string> NombresPorParticipacion { get; } = [];
        public bool SinDatos { get; set; }
        public EfectoRetiradaParticipacionDto? Efecto { get; set; } = new(0, 0);
        public bool FalloEfecto { get; set; }
        public TaskCompletionSource? EsperaRecuento { get; set; }
        public (Type Peticion, TaskCompletionSource Fin)? Espera { get; set; }
        public IReadOnlyList<EmpresaContratistaOpcionDto> Opciones { get; set; } = [];
        public Result ResultadoSalida { get; set; } = Result.Exito();
        public Result ResultadoEdicion { get; set; } = Result.Exito();
        public ActividadCatalogoDto Actividad { get; } = new(Guid.NewGuid(), "montaje", "Montaje", []);
        public bool FalloCatalogo { get; set; }
        public bool FalloFicha { get; set; }
        public Result<Guid> ResultadoAltaActividad { get; set; } = Result.Exito(Guid.NewGuid());
        public IReadOnlyList<RequisitoNoAplicaContratoDto> Requisitos { get; set; }
        public string Rol { get; set; } = Roles.GestorCae;
        public ListaSegura<object> Enviadas { get; } = [];

        public Mediador()
        {
            Requisitos = [.. new[] { EntidadRequisito.Empresa, EntidadRequisito.Trabajador }.Select(entidad =>
                new RequisitoNoAplicaContratoDto(Guid.NewGuid(), Guid.NewGuid(), TipoPlantillaRequisitos.DeCentro, Tipo,
                    "Certificado", entidad, TiposContratacion.Todos, OrigenRequisito.LegalN1, NivelExigencia.N1, true, false, []))];
        }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            if (request is ObtenerContratoAccesoPorIdQuery { ParticipacionARetirar: not null })
            {
                if (EsperaRecuento is { } recuento) await recuento.Task;
            }
            else if (Espera is { } espera && espera.Peticion == request.GetType()) await espera.Fin.Task;
            object? respuesta = request switch
            {
                ObtenerContratoAccesoPorIdQuery when FalloFicha => throw new InvalidOperationException(),
                ObtenerContratoAccesoPorIdQuery { ParticipacionARetirar: not null } when FalloEfecto => throw new InvalidOperationException(),
                ObtenerContratoAccesoPorIdQuery { ParticipacionARetirar: not null } q when q.Id == Contrato.Id =>
                    Contrato with { EfectoRetirada = Efecto },
                ObtenerContratoAccesoPorIdQuery q when q.Id == Contrato.Id =>
                    q.IncluirActividades ? Contrato : Contrato with { Actividades = null },
                ObtenerActividadContratosAccesoQuery => new Dictionary<Guid, int>(),
                ObtenerEstadoInvitacionAltaTecQuery => Invitacion,
                ObtenerCatalogoBaseQuery when FalloCatalogo => throw new InvalidOperationException(),
                ObtenerCatalogoBaseQuery => new CatalogoBaseDto([Actividad], []),
                AnadirActividadContratoCommand => ResultadoAltaActividad,
                QuitarActividadContratoCommand => ResultadoSalida,
                PuedeConsultarHistorialContratoQuery => PermiteHistorial,
                ObtenerCumplimientoInboundAFechaQuery => LeerHistorial(),
                ObtenerRequisitosNoAplicaContratoQuery q => TiposNulos ? null : new RequisitosNoAplicaContratoDto(q.ContratoAccesoId,
                    !Contrato.EstaAbierto, DiaDeNegocio.Hoy(), Requisitos)
                { FechaInicio = Contrato.FechaInicio, FechaFin = Contrato.FechaFin, Inclusiones = Inclusiones },
                ObtenerRespaldosNoAplicaContratoQuery => Array.Empty<RespaldoNoAplicaDto>(),
                ObtenerTiposDocumentoParaIncluirQuery => Array.Empty<TipoDocumentoParaIncluirDto>(),
                ObtenerAsignacionesContratoAccesoQuery => Asignaciones,
                ObtenerCredencialesContratoAccesoQuery => new CredencialesContratoDto(true, DateTime.UnixEpoch, []),
                ObtenerDatosDeFilasContratoAccesoQuery when SinDatos => Array.Empty<DatosFilaContratoAccesoDto>(),
                ObtenerDatosDeFilasContratoAccesoQuery { IncluirNombresDeParticipaciones: true } => new DatosFilaContratoAccesoDto[]
                {
                    new(Contrato.Id, EmpresaNombre, "B12345674", "Nave", "Logística")
                    {
                        NombresPorParticipacion = new Dictionary<Guid, string>(NombresPorParticipacion)
                    }
                },
                ObtenerEmpresasContratistasQuery => Opciones,
                ObtenerPerfilVocabularioActualQuery => PerfilVocabularioTenant.Consultora,
                AnadirParticipacionContratoAccesoCommand => Result.Exito(Guid.NewGuid()),
                ActualizarContratoAccesoCommand => ResultadoEdicion,
                ObtenerContratosReferenciaVinculoQuery => null,
                FijarCondicionesContratoAccesoCommand or CerrarContratoAccesoCommand
                    or RenovarContratoAccesoCommand or VincularTenantContratistaCommand => Result.Exito(),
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
