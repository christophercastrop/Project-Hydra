using Bunit;
using CaeManager.Application.Inbound.CatalogoBase.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.MarcarNoAplicaRequisito;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRequisitosNoAplicaContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRespaldosNoAplicaContrato;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.Configuracion.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

public class ActividadesEnRequisitosTests : BunitContext
{
    private sealed class RelojDelPanel : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);
    }

    private readonly TimeProvider _reloj = new RelojDelPanel();
    private readonly Guid _tipo = Guid.NewGuid();
    private readonly Guid _respaldo = Guid.NewGuid();
    private readonly ActividadCatalogoDto _montaje = new(Guid.NewGuid(), "montaje", "Montaje", []);
    private readonly ActividadCatalogoDto _soldadura = new(Guid.NewGuid(), "soldadura", "Soldadura", []);

    private RequisitoNoAplicaContratoDto Fila(ActividadCatalogoDto actividad, bool vigente = true) =>
        new(Guid.NewGuid(), Guid.NewGuid(), TipoPlantillaRequisitos.PorActividad, _tipo, "Seguro de responsabilidad",
            EntidadRequisito.Empresa, TiposContratacion.Todos, OrigenRequisito.PropioTenant, NivelExigencia.N3, true, true, [])
        {
            ActividadId = actividad.Id,
            CapaNombre = actividad.Nombre,
            SinActividadHoy = !vigente,
            NivelHoy = vigente ? new NivelContratoDto([new VigenciaNivel(ModoVigenciaRequisito.LaPoneElDocumento, null)], 0, true, null, null) : null,
        };

    private IRenderedComponent<PanelRequerimientosContrato> Panel(
        RequisitoNoAplicaContratoDto montaje, bool soldaduraVigente, out MediadorPorFuncion mediador,
        Func<bool>? fallo = null) =>
        Panel([Fila(_soldadura, soldaduraVigente), montaje], [], out mediador, fallo);

    private IRenderedComponent<PanelRequerimientosContrato> Panel(
        IReadOnlyList<RequisitoNoAplicaContratoDto> requisitos, IReadOnlyList<InclusionContratoDto> inclusiones,
        out MediadorPorFuncion mediador, Func<bool>? fallo = null, Func<Task>? esperarLectura = null)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddSingleton(_reloj);
        Services.AddScoped<ToastService>();
        this.ConRolDeEscritura();
        var contrato = Guid.NewGuid();
        var hoy = DiaDeNegocio.Hoy(_reloj);
        RequisitosNoAplicaContratoDto Leer() => new(contrato, false, hoy, requisitos.Select(r =>
            r.ActividadId is not null && fallo?.Invoke() == true
                ? r with { CapaNombre = null, ActividadSinIdentificar = true } : r).ToList())
        { Inclusiones = inclusiones };
        async Task<RequisitosNoAplicaContratoDto?> LeerAsync()
        {
            if (esperarLectura is not null) await esperarLectura();
            return Leer();
        }

        mediador = new MediadorPorFuncion(peticion => peticion switch
        {
            ObtenerRequisitosNoAplicaContratoQuery => LeerAsync(),
            ObtenerRespaldosNoAplicaContratoQuery => new[] { new RespaldoNoAplicaDto(_respaldo, "Acta", hoy, null, 1) },
            MarcarNoAplicaRequisitoCommand => Result.Exito(Guid.NewGuid()),
            _ => throw new InvalidOperationException(peticion.GetType().Name),
        });
        Services.AddSingleton<IMediator>(mediador);
        return Render<PanelRequerimientosContrato>(p => p.Add(c => c.ContratoId, contrato).Add(c => c.Empresa, "Empresa de prueba"));
    }

    [Theory]
    [InlineData("Montaje", "Soldadura")]
    [InlineData("Montaje (montaje)", "Montaje (soldadura)")]
    [InlineData(null, null)]
    public async Task Marcar_por_la_Actividad_envia_solo_el_segundo_requisito(string? nombre, string? otro)
    {
        using var cultura = new CulturaTemporal("es-ES");
        var montaje = Fila(_montaje) with { CapaNombre = nombre };
        var soldadura = Fila(_soldadura) with { CapaNombre = otro };
        var cut = Panel([soldadura, montaje], [], out var mediador);
        nombre ??= $"Actividad {_montaje.Id} retirada del catálogo";
        otro ??= $"Actividad {_soldadura.Id} retirada del catálogo";
        cut.WaitForElement("tbody tr").TextContent.Should().Contain(otro);
        var fila = cut.FindAll("tbody tr")[1];
        fila.TextContent.Should().Contain(nombre);
        await fila.QuerySelector($"button[data-accion=marcar][aria-label$='{nombre}']")!.ClickAsync(new MouseEventArgs());
        cut.Find($"[role=group][aria-label*='{nombre}']").TextContent.Should().Contain("Otra plantilla sigue exigiendo");
        await cut.Find("textarea").InputAsync(new ChangeEventArgs { Value = "Cobertura equivalente para el trabajo" });
        await EscribirAsync(cut, "Nombre y apellidos", "Ana Ruiz");
        await EscribirAsync(cut, "Cargo de quien autoriza", "Dirección");
        await cut.Find("[data-pieza=respaldo] select").ChangeAsync(new ChangeEventArgs { Value = _respaldo.ToString() });
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Registrar como no exigido").ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<MarcarNoAplicaRequisitoCommand>().Single().RequisitoId.Should().Be(montaje.RequisitoId);
    }

    [Theory]
    [InlineData(TipoPlantillaRequisitos.DeCentro)]
    [InlineData(TipoPlantillaRequisitos.ExigenciasClienteEmpresarial)]
    public void Si_falla_el_catalogo_solo_quedan_sin_acciones_las_Actividades(TipoPlantillaRequisitos capa)
    {
        var otra = Fila(_montaje) with { Capa = capa, ActividadId = null, CapaNombre = null };
        var cut = Panel(otra, true, out _, () => true);
        cut.WaitForElement("tbody tr").QuerySelectorAll("button").Should().BeEmpty();
        cut.Find($"[data-requisito='{otra.RequisitoId}'] [data-accion=marcar]");
    }

    [Theory]
    [InlineData("es-ES", "En este nivel", "En conjunto, 2 niveles", "No bloquea el acceso")]
    [InlineData("ca-ES", "En aquest nivell", "En conjunt, 2 nivells", "No bloqueja l’accés")]
    public void Vehiculo_o_maquina_no_bloquea_en_plantilla_ni_en_inclusion_ni_en_conjunto(
        string idioma, string nivel, string conjunto, string efecto)
    {
        using var cultura = new CulturaTemporal(idioma);
        var fila = Fila(_montaje) with
        {
            Capa = TipoPlantillaRequisitos.DeCentro,
            ActividadId = null,
            CapaNombre = null,
            Entidad = EntidadRequisito.VehiculoOMaquina,
            NivelHoy = new NivelContratoDto([new VigenciaNivel(ModoVigenciaRequisito.LaPoneElDocumento, null)], 0, true, 2, true),
        };
        var atributos = new AtributosInclusionRequisito(ModoVigenciaRequisito.LaPoneElDocumento, null, null,
            true, TiposContratacion.Todos, false, null, AmbitoDocumentoRequisito.GeneralTec);
        var ajuste = new AjusteContratoDto(Guid.NewGuid(), Guid.NewGuid(), DiaDeNegocio.Hoy(_reloj), null, "Exigencia local", null, atributos);
        var inclusion = new InclusionContratoDto(fila.TipoDocumentoId, fila.TipoDocumentoNombre, fila.Entidad, ajuste)
        { NivelHoy = fila.NivelHoy };
        var cut = Panel([fila], [inclusion], out _);

        var plantilla = cut.WaitForElement($"[data-requisito='{fila.RequisitoId}']").QuerySelectorAll(".na-ayuda");
        plantilla.Should().HaveCount(2);
        var incluida = cut.Find($"[data-ajuste='{ajuste.AjusteId}']").QuerySelectorAll(".na-fila > span");
        foreach (var elementos in new[] { plantilla, incluida })
        {
            var mensajes = elementos.Select(m => m.TextContent.Trim()).ToList();
            mensajes.Single(m => m.StartsWith(nivel, StringComparison.Ordinal)).Should().EndWith(efecto);
            mensajes.Should().ContainSingle(m => m == $"{conjunto} · {efecto}");
        }
    }

    [Fact]
    public async Task Si_falla_el_catalogo_al_releer_se_puede_descartar_el_borrador_y_ajustar_otra_fila()
    {
        using var cultura = new CulturaTemporal("es-ES");
        var centro = Fila(_montaje) with
        {
            Capa = TipoPlantillaRequisitos.DeCentro,
            ActividadId = null,
            CapaNombre = null,
            ModoPlantilla = ModoVigenciaRequisito.LaPoneElDocumento
        };
        var fallo = false;
        var cut = Panel(centro, true, out _, () => fallo);
        cut.WaitForElement("button[data-accion=marcar][aria-label$='Actividad · Soldadura']").Click();
        cut.Find("textarea").Input("Borrador de la excepción");
        fallo = true;
        cut.Render(p => p.Add(c => c.FechaFin, DiaDeNegocio.Hoy(_reloj).AddDays(5)));

        var ajuste = $"[data-requisito='{centro.RequisitoId}'] [data-accion=crear-ajuste]";
        cut.FindAll("[data-accion=registrar]").Should().BeEmpty();
        cut.WaitForElement(ajuste).Click();
        var dialogo = cut.FindComponent<DrawerFormulario>();
        await cut.InvokeAsync(() => dialogo.Instance.VisibleChanged.InvokeAsync(false));
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Descartar cambios").Click();
        fallo = false;
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar").Click();
        cut.WaitForElement("button[data-accion=marcar][aria-label$='Actividad · Soldadura']");
        cut.FindAll("textarea").Should().BeEmpty();
    }

    [Fact]
    public async Task Reintentar_el_catalogo_suspende_el_registro_y_recupera_el_borrador_de_Centro()
    {
        using var cultura = new CulturaTemporal("es-ES");
        var centro = Fila(_montaje) with { Capa = TipoPlantillaRequisitos.DeCentro, ActividadId = null, CapaNombre = null };
        var espera = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fallo = true;
        var cut = Panel([centro, Fila(_soldadura)], [], out var mediador, () => fallo,
            () => fallo ? Task.CompletedTask : espera.Task);
        cut.WaitForElement($"[data-requisito='{centro.RequisitoId}'] [data-accion=marcar]").Click();
        cut.Find("textarea").Input("Cobertura equivalente para el trabajo");
        await EscribirAsync(cut, "Nombre y apellidos", "Ana Ruiz");
        await EscribirAsync(cut, "Cargo de quien autoriza", "Dirección");
        await cut.Find("[data-pieza=respaldo] select").ChangeAsync(new ChangeEventArgs { Value = _respaldo.ToString() });
        cut.Find("[data-accion=registrar]:not([disabled])");

        fallo = false;
        var reintento = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().HaveCount(2));
        cut.WaitForAssertion(() => cut.FindAll("[data-accion=registrar]").Should().BeEmpty());
        mediador.Enviadas.OfType<MarcarNoAplicaRequisitoCommand>().Should().BeEmpty();
        espera.SetResult(true);
        await reintento;

        await cut.Find("[data-accion=registrar]:not([disabled])").ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<MarcarNoAplicaRequisitoCommand>().Should().ContainSingle()
            .Which.RequisitoId.Should().Be(centro.RequisitoId);
    }

    [Fact]
    public void Un_borrador_impide_ajustar_su_propia_fila_pero_no_las_demas()
    {
        var montaje = Fila(_montaje) with { ModoPlantilla = ModoVigenciaRequisito.LaPoneElDocumento };
        var soldadura = Fila(_soldadura) with { ModoPlantilla = ModoVigenciaRequisito.LaPoneElDocumento };
        var cut = Panel([montaje, soldadura], [], out _);
        var primera = $"[data-requisito='{montaje.RequisitoId}']";
        cut.WaitForElement($"{primera} [data-accion=marcar]").Click();
        cut.FindAll($"{primera} [data-accion=crear-ajuste]").Should().BeEmpty();
        cut.Find($"[data-requisito='{soldadura.RequisitoId}'] [data-accion=crear-ajuste]");
    }

    [Fact]
    public void La_Actividad_futura_excluida_por_pais_no_ofrece_ajuste()
    {
        using var cultura = new CulturaTemporal("es-ES");
        var fila = Fila(_montaje, false) with { ExcluidoPorPais = true, ModoPlantilla = ModoVigenciaRequisito.LaPoneElDocumento };
        var cut = Panel(fila, true, out _);
        var requisito = cut.WaitForElement($"[data-requisito='{fila.RequisitoId}']");
        requisito.TextContent.Should().Contain("Hoy no se exige: su actividad no está vigente").And.Contain("por el país");
        requisito.QuerySelectorAll("[data-accion=crear-ajuste]").Should().BeEmpty();
    }

    [Fact]
    public void La_Actividad_no_vigente_no_se_anuncia_como_exigida_ni_genera_un_aviso_de_otra_plantilla()
    {
        using var cultura = new CulturaTemporal("es-ES");
        var cut = Panel(Fila(_montaje), false, out _);
        cut.WaitForElement("table");
        var fila = cut.FindAll("tbody tr").Single(f => f.TextContent.Contains("Soldadura"));
        fila.TextContent.Should().Contain("Hoy no se exige: su actividad no está vigente").And.NotContain("Se exige");
        cut.Find("button[data-accion=marcar][aria-label$='Actividad · Montaje']").Click();
        cut.Find("[role=group][aria-label*='Montaje']").TextContent.Should().NotContain("Otra plantilla");
    }

    private static async Task EscribirAsync(IRenderedComponent<PanelRequerimientosContrato> cut, string marcador, string valor)
    {
        var campo = cut.Find($"input[placeholder='{marcador}']");
        var tecleo = campo.InputAsync(new ChangeEventArgs { Value = valor });
        await campo.BlurAsync(new FocusEventArgs());
        await tecleo;
    }
}
