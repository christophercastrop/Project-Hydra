using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.CatalogoBase.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActividadesContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerActividadContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRequisitosNoAplicaContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRespaldosNoAplicaContrato;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Components;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public sealed partial class PanelParticipacionesContratoTests
{
    private const string Actividades = "[data-pieza=actividades-contrato]";
    private const string Motivo = ".modal-contenido input:not([data-campo-fecha]):not([type=hidden])";
    private const string Alta = "Añadir Actividad";
    private const string Retirada = "Retirar Actividad";

    private ActividadContratoDto Fila(int inicio, int? fin = null) =>
        new(Guid.NewGuid(), _mediador.Actividad.Id, _hoy.AddDays(inicio),
            fin is { } dias ? _hoy.AddDays(dias) : null, false, Guid.NewGuid());

    private static Task VerPestanaAsync(IRenderedComponent<ContratoAccesoDetalle> cut, string titulo) =>
        cut.FindAll("[role=tab]").Single(t => t.TextContent.Contains(titulo)).ClickAsync(new MouseEventArgs());

    private async Task<IRenderedComponent<ContratoAccesoDetalle>> VerActividadesAsync(
        ActividadContratoDto[] filas, string rol = Roles.GestorCae, bool abierto = true)
    {
        _mediador.Requisitos = [];
        var cut = await AbrirAsync([_primera], rol, abierto, actividades: filas);
        await VerPestanaAsync(cut, "Actividades");
        return cut;
    }

    [Fact]
    public async Task El_alta_envia_la_Actividad_del_catalogo_y_su_fecha_relee_la_ficha_y_actualiza_los_requisitos()
    {
        var cut = await VerActividadesAsync([]);
        await VerPestanaAsync(cut, "Requerimientos");
        cut.Markup.Should().Contain("Este contrato no tiene requerimientos");
        await VerPestanaAsync(cut, "Actividades");
        await PulsarAsync(cut, Alta, Actividades);
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = _mediador.Actividad.Id.ToString() });
        var nueva = Fila(2);
        await FechaAsync(cut, nueva.PrimerDia);
        _mediador.Contrato = _mediador.Contrato with { Actividades = [nueva] };
        _mediador.Requisitos = [new(Guid.NewGuid(), Guid.NewGuid(), TipoPlantillaRequisitos.PorActividad,
            Guid.NewGuid(), "Formación en montaje", EntidadRequisito.Empresa, TiposContratacion.Todos,
            OrigenRequisito.Convenio, NivelExigencia.N2, true, true, []) { ModoPlantilla = ModoVigenciaRequisito.Fija, MesesPlantilla = 12 }];
        await PulsarAsync(cut, Alta, ".modal-pie");

        _mediador.Enviadas.OfType<AnadirActividadContratoCommand>().Should().ContainSingle()
            .Which.Should().Be(new AnadirActividadContratoCommand(_mediador.Contrato.Id, nueva.ActividadId, nueva.PrimerDia));
        _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().HaveCount(2).And.OnlyContain(q => q.IncluirActividades);
        _mediador.Enviadas.OfType<ObtenerActividadContratosAccesoQuery>().Should().HaveCount(2)
            .And.OnlyContain(q => q.ContratoIds.Count == 1 && q.ContratoIds.Contains(_mediador.Contrato.Id));
        _mediador.Enviadas.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().HaveCount(2)
            .And.OnlyContain(q => q.ContratoAccesoId == _mediador.Contrato.Id);
        _mediador.Enviadas.OfType<ObtenerRespaldosNoAplicaContratoQuery>().Should().HaveCount(2);
        cut.Find("[data-pieza=tabla-requerimientos]").TextContent.Should().Contain("Formación en montaje");
        cut.FindAll("[data-accion=incluir-requisito]").Should().ContainSingle();
        cut.FindAll("[data-accion=crear-ajuste]").Should().ContainSingle()
            .Which.GetAttribute("aria-label").Should().Contain("Formación en montaje");
        await VerPestanaAsync(cut, "Actividades");
        cut.Find($"{Actividades} tbody").TextContent.Should().Contain("Montaje").And.Contain("Prevista");
    }

    [Fact]
    public async Task El_alta_impide_una_fecha_pasada_y_conserva_la_seleccion_si_hay_solape()
    {
        var cut = await VerActividadesAsync([Fila(-2)]);
        await PulsarAsync(cut, Alta, Actividades);
        var id = _mediador.Actividad.Id.ToString();
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = id });
        await FechaAsync(cut, _hoy.AddDays(-1));
        await PulsarAsync(cut, Alta, ".modal-pie");
        _mediador.Enviadas.OfType<AnadirActividadContratoCommand>().Should().BeEmpty();

        _mediador.ResultadoAltaActividad = Result.Fallo<Guid>(ActividadContratoErrores.Solapada);
        await FechaAsync(cut, _hoy.AddDays(1));
        await PulsarAsync(cut, Alta, ".modal-pie");
        cut.Find(".modal-contenido [role=alert]").TextContent.Should().Contain("ya figura");
        cut.FindComponent<CampoSelect>().Instance.Valor.Should().Be(id);
        _mediador.Enviadas.OfType<AnadirActividadContratoCommand>().Should().ContainSingle();
        _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(false, "Retirar Actividad")]
    [InlineData(true, "Anular Actividad")]
    public async Task La_salida_exige_motivo_y_envia_la_version_de_la_Actividad_y_el_ultimo_dia_solo_al_retirar(bool anular, string accion)
    {
        var fila = Fila(anular ? 2 : -1);
        var cut = await VerActividadesAsync([fila]);
        await PulsarAsync(cut, accion, Actividades);
        await PulsarAsync(cut, accion, ".modal-pie");
        _mediador.Enviadas.OfType<QuitarActividadContratoCommand>().Should().BeEmpty();
        await cut.Find(Motivo).InputAsync(new ChangeEventArgs { Value = "Trabajo cancelado" });
        DateOnly? fin = anular ? null : _hoy.AddDays(3);
        if (fin is { } ultimo) await FechaAsync(cut, ultimo);
        else cut.FindAll("input[data-campo-fecha]").Should().BeEmpty();
        await PulsarAsync(cut, accion, ".modal-pie");

        _mediador.Enviadas.OfType<QuitarActividadContratoCommand>().Should().ContainSingle()
            .Which.Should().Be(new QuitarActividadContratoCommand(fila.Id, fin, "Trabajo cancelado", fila.Version));
        _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().HaveCount(2);
        _mediador.Enviadas.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().ContainSingle();
    }

    [Fact]
    public async Task Una_version_antigua_conserva_el_motivo_y_la_fecha_y_bloquea_el_reenvio()
    {
        var cut = await VerActividadesAsync([Fila(-2)]);
        await PulsarAsync(cut, Retirada, Actividades);
        var fin = _hoy.AddDays(3);
        await FechaAsync(cut, fin);
        await cut.Find(Motivo).InputAsync(new ChangeEventArgs { Value = "Fin del montaje" });
        _mediador.ResultadoSalida = Result.Fallo(Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Conflicto"));
        await PulsarAsync(cut, Retirada, ".modal-pie");

        cut.Find(".modal-contenido [role=alert]").TextContent.Should().Contain("La Actividad ha cambiado");
        cut.FindComponent<CampoTexto>().Instance.Valor.Should().Be("Fin del montaje");
        cut.Find(Motivo).HasAttribute("disabled").Should().BeFalse();
        cut.FindComponent<CampoFecha>().Instance.Valor.Should().Be(fin);
        cut.Find(".modal-pie button:last-child").HasAttribute("disabled").Should().BeTrue();
        await cut.InvokeAsync(() => cut.FindComponent<DialogoConfirmacion>().Instance.OnConfirmar.InvokeAsync());
        _mediador.Enviadas.OfType<QuitarActividadContratoCommand>().Should().ContainSingle();
        _mediador.Enviadas.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(0, 0, "Vigente")]
    [InlineData(5, 5, "Prevista")]
    [InlineData(5, null, "Prevista")]
    public async Task Una_Actividad_que_empieza_el_ultimo_dia_o_sin_fin_de_contrato_sigue_dentro_de_vigencia(
        int inicio, int? finContrato, string estado)
    {
        var cut = await VerActividadesAsync([Fila(inicio)]);
        _mediador.Contrato = _mediador.Contrato with { FechaFin = finContrato is { } dias ? _hoy.AddDays(dias) : null };
        cut.FindComponent<PanelActividadesContrato>().Render(p => p.Add(c => c.Contrato, _mediador.Contrato));

        cut.Find($"{Actividades} tbody td:nth-child(2)").TextContent.Trim().Should().Be(estado);
    }

    [Fact]
    public async Task Si_la_Actividad_empieza_tras_el_fin_contratado_el_cierre_posterior_no_le_da_vigencia()
    {
        var cut = await VerActividadesAsync([Fila(0)], abierto: false);
        _mediador.Contrato = _mediador.Contrato with { FechaFin = _hoy.AddDays(-1) };
        cut.FindComponent<PanelActividadesContrato>().Render(p => p.Add(c => c.Contrato, _mediador.Contrato));

        cut.Find($"{Actividades} tbody td:nth-child(2)").TextContent.Trim().Should().Be("Fuera de vigencia");
        cut.Find($"{Actividades} tbody td:nth-child(4)").TextContent.Should().Be("—");
    }

    [Theory]
    [InlineData(1, null, 0)]
    [InlineData(0, null, 0)]
    [InlineData(-1, null, -1)]
    [InlineData(-1, -2, -2)]
    [InlineData(null, null, 0)]
    public async Task El_ultimo_dia_es_el_menor_entre_el_de_la_Actividad_el_fin_contratado_y_el_cierre_real(
        int? finContrato, int? finActividad, int ultimoDia)
    {
        var cut = await VerActividadesAsync([Fila(-5, finActividad)], abierto: false);
        _mediador.Contrato = _mediador.Contrato with { FechaFin = finContrato is { } dias ? _hoy.AddDays(dias) : null };
        cut.FindComponent<PanelActividadesContrato>().Render(p => p.Add(c => c.Contrato, _mediador.Contrato));

        cut.Find($"{Actividades} tbody td:nth-child(4)").TextContent.Should().Be(MascaraFecha.Formatear(_hoy.AddDays(ultimoDia)));
    }

    [Fact]
    public async Task Si_el_fin_se_acorta_antes_del_primer_dia_solo_se_puede_anular_y_no_se_muestra_un_fin_imposible()
    {
        var fila = Fila(5);
        var cut = await VerActividadesAsync([fila]);
        _mediador.Contrato = _mediador.Contrato with { FechaFin = _hoy.AddDays(2) };
        cut.FindComponent<PanelActividadesContrato>().Render(p => p.Add(c => c.Contrato, _mediador.Contrato));

        cut.Find($"{Actividades} tbody td:nth-child(2)").TextContent.Trim().Should().Be("Fuera de vigencia");
        cut.Find($"{Actividades} tbody td:nth-child(4)").TextContent.Should().Be("—");
        cut.FindAll($"{Actividades} tbody button").Should().ContainSingle().Which.TextContent.Trim().Should().Be("Anular Actividad");
        await PulsarAsync(cut, "Anular Actividad", Actividades);
        await cut.Find(Motivo).InputAsync(new ChangeEventArgs { Value = "Se acortó el contrato" });
        await PulsarAsync(cut, "Anular Actividad", ".modal-pie");
        _mediador.Enviadas.OfType<QuitarActividadContratoCommand>().Should().ContainSingle()
            .Which.Should().Be(new QuitarActividadContratoCommand(fila.Id, null, "Se acortó el contrato", fila.Version));
    }

    [Fact]
    public async Task Si_se_pierde_la_edicion_con_el_dialogo_abierto_se_explica_y_se_bloquea_la_confirmacion()
    {
        var cut = await VerActividadesAsync([]);
        await PulsarAsync(cut, Alta, Actividades);
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = _mediador.Actividad.Id.ToString() });
        cut.FindComponent<PanelActividadesContrato>().Render(p => p.Add(c => c.PuedeEscribir, false));

        cut.Find(".modal-contenido [role=alert]").TextContent.Should().Contain("Ya no puedes editar las Actividades");
        cut.Find(".modal-pie button:last-child").HasAttribute("disabled").Should().BeTrue();
        await cut.InvokeAsync(() => cut.FindComponent<DialogoConfirmacion>().Instance.OnConfirmar.InvokeAsync());
        _mediador.Enviadas.OfType<AnadirActividadContratoCommand>().Should().BeEmpty();
    }

    private async Task<(IRenderedComponent<ContratoAccesoDetalle> Cut, TaskCompletionSource Lectura, Task Recarga)>
        VerActividadesConRecargaPendienteAsync(ActividadContratoDto[]? actividades)
    {
        var cut = await AbrirAsync([_primera, _segunda], vinculado: true, actividades: actividades);
        await VerPestanaAsync(cut, "Trabajadores");
        var lectura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Espera = (typeof(ObtenerContratoAccesoPorIdQuery), lectura);
        var recarga = PulsarAsync(cut, "Actualizar la lista", "[data-pieza=asignaciones]");
        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().HaveCount(2));

        await VerPestanaAsync(cut, "Actividades");
        return (cut, lectura, recarga);
    }

    [Fact]
    public async Task Si_la_recarga_desmonta_el_panel_antes_del_conflicto_se_avisa_de_que_no_se_guardo_sin_pedir_copiar()
    {
        var (cut, lectura, recarga) = await VerActividadesConRecargaPendienteAsync([Fila(-2)]);
        await PulsarAsync(cut, Retirada, Actividades);
        await cut.Find(Motivo).InputAsync(new ChangeEventArgs { Value = "Fin del montaje" });
        _mediador.ResultadoSalida = Result.Fallo(ConcurrenciaOptimista.Conflicto("esta Actividad del contrato"));
        var orden = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Espera = (typeof(QuitarActividadContratoCommand), orden);
        var retirada = PulsarAsync(cut, Retirada, ".modal-pie");
        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<QuitarActividadContratoCommand>().Should().ContainSingle());

        lectura.SetException(new InvalidOperationException());
        await recarga;
        cut.WaitForAssertion(() => cut.FindComponents<PanelActividadesContrato>().Should().BeEmpty());
        orden.SetResult();
        await retirada;

        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle(m => m.Tono == TonoToast.Error)
            .Which.Mensaje.Should().Be("La Actividad ha cambiado. Tus cambios no se han guardado. Vuelve a abrir la ficha del contrato e inténtalo de nuevo.");
    }

    [Theory]
    [InlineData(false, "Esta Actividad ya figura en el contrato en alguna de esas fechas.")]
    [InlineData(true, "No se pudo completar la acción. Inténtalo de nuevo.")]
    public async Task Si_se_desmonta_el_panel_de_Actividades_el_rechazo_o_la_excepcion_se_avisa_una_sola_vez(
        bool excepcion, string mensaje)
    {
        var (cut, lectura, recarga) = await VerActividadesConRecargaPendienteAsync([]);
        await PulsarAsync(cut, Alta, Actividades);
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = _mediador.Actividad.Id.ToString() });
        _mediador.ResultadoAltaActividad = Result.Fallo<Guid>(ActividadContratoErrores.Solapada);
        var orden = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Espera = (typeof(AnadirActividadContratoCommand), orden);
        var alta = PulsarAsync(cut, Alta, ".modal-pie");
        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<AnadirActividadContratoCommand>().Should().ContainSingle());
        lectura.SetException(new InvalidOperationException());
        await recarga;
        cut.Markup.Should().Contain("No se pudieron cargar los contratos de acceso");
        cut.FindComponents<PanelActividadesContrato>().Should().BeEmpty();

        if (excepcion) orden.SetException(new InvalidOperationException());
        else orden.SetResult();
        await alta;
        Services.GetRequiredService<ToastService>().Mensajes.Should()
            .ContainSingle(m => m.Mensaje == mensaje && m.Tono == TonoToast.Error);
    }

    [Fact]
    public async Task El_ultimo_dia_es_inclusivo_y_una_Actividad_ya_cerrada_no_se_retira_dos_veces()
    {
        var cut = await VerActividadesAsync([Fila(-8, -4), Fila(-3, 0), Fila(3) with { Anulada = true }]);
        var tabla = cut.Find($"{Actividades} tbody");
        tabla.TextContent.Should().Contain("Pasada").And.Contain("Vigente").And.Contain("Anulada");
        tabla.QuerySelectorAll("button").Should().BeEmpty();
    }

    [Theory]
    [InlineData(Roles.Consulta, true, false)]
    [InlineData(Roles.GestorCae, false, false)]
    [InlineData(Roles.GestorCae, true, true)]
    public async Task Sin_escritura_o_con_el_contrato_cerrado_o_vencido_solo_se_consultan_las_Actividades(
        string rol, bool abierto, bool vencido)
    {
        var cut = await AbrirAsync([_primera], rol, abierto, fin: vencido ? _hoy.AddDays(-1) : null,
            actividades: [Fila(-2), Fila(2)]);
        await VerPestanaAsync(cut, "Actividades");
        cut.Find(Actividades).TextContent.Should().Contain("Montaje");
        cut.FindAll($"{Actividades} button").Should().BeEmpty();
    }

    [Fact]
    public void Las_Actividades_homonimas_se_distinguen_tambien_al_anadir_y_retirar()
    {
        using var cultura = new CulturaTemporal("es-ES");
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<ToastService>();
        var a = _mediador.Actividad;
        var b = a with { Id = Guid.NewGuid(), Codigo = "montaje-altura" };
        Services.AddSingleton<MediatR.IMediator>(new MediadorPorFuncion(q => q is ObtenerCatalogoBaseQuery
            ? new CatalogoBaseDto([a, b], []) : throw new InvalidOperationException()));
        var contrato = new ContratoAccesoDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), _primera.EmpresaContratistaId,
            _hoy.AddDays(-5), null, null, true, true, null, Guid.NewGuid(),
            EstadoContratoAcceso.Activo, null, null, null, null, null, null, [_primera], Vinculado: false)
        { Actividades = [Fila(-2), Fila(-1) with { ActividadId = b.Id }] };
        var cut = Render<PanelActividadesContrato>(p => p.Add(c => c.Contrato, contrato).Add(c => c.PuedeEscribir, true));

        cut.FindAll("tbody td:first-child").Select(c => c.TextContent)
            .Should().Equal("Montaje (montaje)", "Montaje (montaje-altura)");
        cut.Find("tbody tr:last-child button").GetAttribute("aria-label").Should().Contain("Montaje (montaje-altura)");
        cut.FindAll("button").Single(boton => boton.TextContent.Trim() == Alta).Click();
        cut.FindAll("option").Skip(1).Select(o => o.TextContent)
            .Should().Equal("Montaje (montaje)", "Montaje (montaje-altura)");
    }

    [Fact]
    public async Task Las_Actividades_retiradas_del_catalogo_se_distinguen_en_la_tabla_el_boton_y_el_dialogo()
    {
        var a = Fila(-2) with { ActividadId = Guid.NewGuid() };
        var b = Fila(-2) with { ActividadId = Guid.NewGuid() };
        var cut = await VerActividadesAsync([a, b]);
        var nombreB = $"Actividad {b.ActividadId} retirada del catálogo";
        cut.FindAll($"{Actividades} tbody td:first-child").Select(c => c.TextContent).Should()
            .Equal($"Actividad {a.ActividadId} retirada del catálogo", nombreB);
        var segunda = $"{Actividades} tbody tr:last-child";
        cut.Find($"{segunda} button").GetAttribute("aria-label").Should().Contain(nombreB);
        await PulsarAsync(cut, Retirada, segunda);
        cut.Find(".modal-contenido").TextContent.Should().Contain(nombreB);
    }

    [Fact]
    public async Task Las_Actividades_retiradas_conservan_su_identidad_si_otra_se_intercala_entre_lecturas()
    {
        var a = Fila(2) with { ActividadId = Guid.NewGuid() };
        var b = Fila(3) with { ActividadId = Guid.NewGuid() };
        var cut = await VerActividadesAsync([a, b]);
        var nombres = cut.FindAll($"{Actividades} tbody td:first-child").Select(c => c.TextContent).ToArray();
        var nueva = Fila(1) with { ActividadId = Guid.NewGuid() };
        _mediador.Contrato = _mediador.Contrato with { Actividades = [nueva, a, b] };
        var tipo = Guid.NewGuid();
        RequisitoNoAplicaContratoDto FilaDe(ActividadContratoDto actividad) =>
            new(Guid.NewGuid(), Guid.NewGuid(), TipoPlantillaRequisitos.PorActividad, tipo, "Seguro",
                EntidadRequisito.Empresa, TiposContratacion.Todos, OrigenRequisito.PropioTenant, NivelExigencia.N3, true, true, [])
            { ActividadId = actividad.ActividadId, SinActividadHoy = true };
        var primera = FilaDe(a);
        var segunda = FilaDe(b);
        _mediador.Requisitos = [FilaDe(nueva), primera, segunda];
        await VerPestanaAsync(cut, "Requerimientos");

        cut.Find($"[data-requisito='{primera.RequisitoId}']").TextContent.Should().Contain(nombres[0]);
        cut.Find($"[data-requisito='{segunda.RequisitoId}']").TextContent.Should().Contain(nombres[1]);
        _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(true, "Revisa la Actividad elegida y las fechas")]
    [InlineData(false, "La Actividad elegida ya no está disponible en el catálogo")]
    public async Task Si_la_Actividad_deja_de_estar_disponible_durante_el_alta_el_aviso_identifica_la_eleccion(
        bool invalida, string aviso)
    {
        var cut = await VerActividadesAsync([]);
        await PulsarAsync(cut, Alta, Actividades);
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = _mediador.Actividad.Id.ToString() });
        _mediador.ResultadoAltaActividad = Result.Fallo<Guid>(invalida
            ? ActividadContratoErrores.Invalida("Actividad retirada")
            : ActividadContratoErrores.ActividadNoEncontrada);
        await PulsarAsync(cut, Alta, ".modal-pie");

        cut.Find(".modal-contenido [role=alert]").TextContent.Should().Contain(aviso);
        _mediador.Enviadas.OfType<AnadirActividadContratoCommand>().Should().ContainSingle();
    }

    [Fact]
    public async Task Si_las_Actividades_llegan_sin_remontar_el_panel_se_carga_el_catalogo_una_sola_vez()
    {
        var (cut, lectura, recarga) = await VerActividadesConRecargaPendienteAsync(null);
        var panel = cut.FindComponent<PanelActividadesContrato>().Instance;
        _mediador.Enviadas.OfType<ObtenerCatalogoBaseQuery>().Should().BeEmpty();
        _mediador.Contrato = _mediador.Contrato with { Actividades = [Fila(-2)] };
        lectura.SetResult();
        await recarga;

        cut.WaitForAssertion(() => cut.Find(Actividades).TextContent.Should().Contain("Montaje").And.Contain(Alta));
        cut.FindComponent<PanelActividadesContrato>().Instance.Should().BeSameAs(panel);
        await PulsarAsync(cut, "Finalizar", Cabecera);
        _mediador.Enviadas.OfType<ObtenerCatalogoBaseQuery>().Should().ContainSingle();
    }

    [Fact]
    public async Task Un_fallo_del_catalogo_no_se_presenta_como_lista_vacia_y_admite_reintentar()
    {
        _mediador.FalloCatalogo = true;
        var cut = await VerActividadesAsync([Fila(-2)]);
        cut.Find($"{Actividades} [role=alert]").TextContent.Should().Contain("No se han podido consultar");
        cut.Find(Actividades).TextContent.Should().NotContain(Alta).And.NotContain(Retirada);
        _mediador.FalloCatalogo = false;
        await PulsarAsync(cut, "Volver a consultar las Actividades", Actividades);
        cut.Find(Actividades).TextContent.Should().Contain("Montaje").And.Contain(Retirada);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Si_se_navega_durante_AlActualizar_o_AlReleer_solo_se_resuelve_la_ultima_ficha(bool guardar, bool volver)
    {
        var cut = await AbrirAsync([_primera], actividades: guardar ? [] : null);
        await VerPestanaAsync(cut, "Actividades");
        if (guardar)
        {
            await PulsarAsync(cut, Alta, Actividades);
            await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = _mediador.Actividad.Id.ToString() });
        }

        var inicial = _mediador.Contrato;
        var lectura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Espera = (typeof(ObtenerContratoAccesoPorIdQuery), lectura);
        var recarga = guardar ? PulsarAsync(cut, Alta, ".modal-pie") : PulsarAsync(cut, "Volver a consultar las Actividades", Actividades);
        try
        {
            cut.WaitForAssertion(() => _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().HaveCount(2));
            _mediador.Contrato = inicial with { Id = Guid.NewGuid() };
            cut.Render(p => p.Add(c => c.Id, _mediador.Contrato.Id));
            if (volver)
            {
                _mediador.Contrato = inicial;
                cut.Render(p => p.Add(c => c.Id, inicial.Id));
            }
        }
        finally
        {
            lectura.TrySetResult();
            await recarga;
        }

        cut.WaitForAssertion(() => cut.FindComponent<EditarCondicionesContratoDrawer>().Instance.Contrato.Id.Should().Be(_mediador.Contrato.Id));
        _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Select(q => q.Id).Should().Equal(inicial.Id, inicial.Id, _mediador.Contrato.Id);
        _mediador.Enviadas.OfType<ObtenerActividadContratosAccesoQuery>().Should().HaveCount(2);
    }

    [Fact]
    public async Task Si_falla_la_relectura_tras_guardar_se_reintenta_solo_la_lectura()
    {
        var cut = await VerActividadesAsync([]);
        await PulsarAsync(cut, Alta, Actividades);
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = _mediador.Actividad.Id.ToString() });
        _mediador.FalloFicha = true;
        await PulsarAsync(cut, Alta, ".modal-pie");
        cut.Markup.Should().Contain("No se pudieron cargar los contratos de acceso");
        _mediador.FalloFicha = false;
        await PulsarAsync(cut, "Reintentar", ".contenedor-pagina");
        _mediador.Enviadas.OfType<AnadirActividadContratoCommand>().Should().ContainSingle();
        _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().HaveCount(3);
        _mediador.Enviadas.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_cabecera_y_Actividades_no_abren_dos_dialogos(bool primeroCabecera)
    {
        var cut = await VerActividadesAsync([]);
        if (primeroCabecera) await PulsarAsync(cut, "Finalizar", Cabecera);
        await PulsarAsync(cut, Alta, Actividades);
        if (!primeroCabecera) await PulsarAsync(cut, "Finalizar", Cabecera);
        cut.FindAll("[role=dialog]").Should().ContainSingle().Which.TextContent.Should()
            .Contain(primeroCabecera ? "Finalizar contrato" : Alta);
    }
}
