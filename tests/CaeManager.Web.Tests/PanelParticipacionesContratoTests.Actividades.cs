using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActividadesContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRequisitosNoAplicaContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRespaldosNoAplicaContrato;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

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
            Guid.NewGuid(), "Formación en montaje", EntidadRequisito.Empresa, OrigenRequisito.Convenio,
            NivelExigencia.N2, true, true, [])];
        await PulsarAsync(cut, Alta, ".modal-pie");

        _mediador.Enviadas.OfType<AnadirActividadContratoCommand>().Should().ContainSingle()
            .Which.Should().Be(new AnadirActividadContratoCommand(_mediador.Contrato.Id, nueva.ActividadId, nueva.PrimerDia));
        _mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().HaveCount(2).And.OnlyContain(q => q.IncluirActividades);
        _mediador.Enviadas.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().HaveCount(2)
            .And.OnlyContain(q => q.ContratoAccesoId == _mediador.Contrato.Id);
        _mediador.Enviadas.OfType<ObtenerRespaldosNoAplicaContratoQuery>().Should().HaveCount(2);
        cut.Find("[data-pieza=tabla-requerimientos]").TextContent.Should().Contain("Formación en montaje");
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
        cut.Find(Motivo).GetAttribute("value").Should().Be("Fin del montaje");
        cut.Find("input[data-campo-fecha]").GetAttribute("value").Should().Be(MascaraFecha.Formatear(fin));
        cut.Find(".modal-pie button:last-child").HasAttribute("disabled").Should().BeTrue();
        await cut.InvokeAsync(() => cut.FindComponent<DialogoConfirmacion>().Instance.OnConfirmar.InvokeAsync());
        _mediador.Enviadas.OfType<QuitarActividadContratoCommand>().Should().ContainSingle();
        _mediador.Enviadas.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().BeEmpty();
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
    [InlineData(Roles.Consulta, true)]
    [InlineData(Roles.GestorCae, false)]
    public async Task Sin_escritura_o_con_el_contrato_cerrado_solo_se_consultan_las_Actividades(string rol, bool abierto)
    {
        var cut = await VerActividadesAsync([Fila(-2), Fila(2)], rol, abierto);
        cut.Find(Actividades).TextContent.Should().Contain("Montaje");
        cut.FindAll($"{Actividades} button").Should().BeEmpty();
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
