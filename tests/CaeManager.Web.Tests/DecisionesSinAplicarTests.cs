using Bunit;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.Validacion;
using CaeManager.Web.Features.Inbound.Validacion.Components;
using CaeManager.Web.Features.Inbound.Validacion.Pages;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>Las decisiones sin aplicar y su cierre a mano sobre la cola, con los dobles de <see cref="ValidacionInboundConBackendTests"/>.</summary>
public partial class ValidacionInboundConBackendTests
{
    private static VeredictoSinAplicarInboundDto SinAplicar(string tipo = "Seguro de prueba", string? quien = "Marta Ruiz",
        TipoVeredictoInbound decision = TipoVeredictoInbound.Validado, string? centro = "Planta Huesca") =>
        new(Guid.NewGuid(), centro, tipo, decision, quien, new DateTime(2026, 10, 20, 9, 0, 0, DateTimeKind.Utc));

    private static void Confirmar<T>(IRenderedComponent<T> cut, Guid decision) where T : Microsoft.AspNetCore.Components.IComponent
    {
        cut.Find($"[data-decision='{decision}'] button").Click();
        cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Cerrar sin aplicar").Click();
    }

    [Fact]
    public void Sin_decisiones_por_aplicar_la_cola_no_pinta_nada_de_ellas()
    {
        var cut = Render<DocumentosPorValidar>();

        _mediador.LecturasSinAplicar.Should().Be(1);
        cut.FindAll(".dsa").Should().BeEmpty();
    }

    [Fact]
    public void Las_decisiones_sin_aplicar_dicen_que_se_decidio_quien_y_donde()
    {
        var validada = SinAplicar();
        var rechazada = SinAplicar("Formación de prueba", quien: null, TipoVeredictoInbound.Rechazado, centro: null);
        _mediador.SinAplicar.AddRange([validada, rechazada]);
        _mediador.TotalSinAplicar = 21;

        var cut = Render<DocumentosPorValidar>();

        cut.Find(".dsa-titulo").TextContent.Should().Be("21 decisiones sin aplicar");
        cut.Find(".dsa").TextContent.Should().Contain("Se muestran las 2 más antiguas.");
        cut.Find($"[data-decision='{validada.Id}']").TextContent.Should().Contain("Seguro de prueba").And.Contain("Planta Huesca")
            .And.Contain("Validado por Marta Ruiz el ");
        cut.Find($"[data-decision='{rechazada.Id}']").TextContent.Should().Contain("Centro eliminado").And.Contain("Rechazado el ").And.NotContain(" por ");
    }

    [Fact]
    public async Task Filtrar_la_cola_no_vuelve_a_leer_las_decisiones_sin_aplicar()
    {
        _mediador.SinAplicar.Add(SinAplicar());
        var cut = Render<DocumentosPorValidar>();

        await cut.Find("input[data-filtro-pantalla]").InputAsync(new() { Value = "Ana" });

        cut.FindAll("tr[data-documento]").Should().ContainSingle();
        cut.FindAll(".dsa").Should().ContainSingle();
        _mediador.LecturasSinAplicar.Should().Be(1);
    }

    [Fact]
    public void Las_decisiones_que_no_caben_se_ven_pidiendo_mas_y_siguen_ahi_tras_cerrar_una()
    {
        _mediador.SinAplicar.AddRange(Enumerable.Range(0, 2 * ObtenerVeredictosSinAplicarInboundQuery.Tramo).Select(_ => SinAplicar()));
        var ultima = _mediador.SinAplicar[^1];
        var cut = Render<DocumentosPorValidar>();
        cut.FindAll("[data-decision]").Should().HaveCount(ObtenerVeredictosSinAplicarInboundQuery.Tramo);

        VerMas(cut).Single().Click();

        cut.WaitForAssertion(() => cut.FindAll($"[data-decision='{ultima.Id}']").Should().ContainSingle());
        VerMas(cut).Should().BeEmpty("ya están todas");
        cut.Find(".dsa").TextContent.Should().NotContain("más antiguas");

        Confirmar(cut, ultima.Id);

        cut.WaitForAssertion(() => _mediador.LecturasSinAplicar.Should().Be(3));
        cut.WaitForAssertion(() => cut.FindAll("[data-decision]").Should().HaveCount(2 * ObtenerVeredictosSinAplicarInboundQuery.Tramo - 1));
    }

    [Fact]
    public void Si_falla_al_pedir_mas_decisiones_siguen_las_que_estaban_y_reintentar_trae_las_nuevas()
    {
        _mediador.SinAplicar.AddRange(Enumerable.Range(0, ObtenerVeredictosSinAplicarInboundQuery.Tramo + 1).Select(_ => SinAplicar()));
        var cut = Render<DocumentosPorValidar>();
        _mediador.FalloSinAplicar = new IOException("La base no responde.");
        VerMas(cut).Single().Click();
        cut.WaitForAssertion(() => cut.Find(".dsa").TextContent.Should().Contain("No se han podido leer"));
        cut.FindAll("[data-decision]").Should().HaveCount(ObtenerVeredictosSinAplicarInboundQuery.Tramo);

        Reintentar(cut).Click();
        cut.WaitForAssertion(() => _mediador.LecturasSinAplicar.Should().Be(3));
        cut.WaitForAssertion(() => cut.FindAll("[data-decision]").Should().HaveCount(ObtenerVeredictosSinAplicarInboundQuery.Tramo, "otro fallo tampoco las quita"));
        _mediador.FalloSinAplicar = null;

        cut.WaitForAssertion(() => Reintentar(cut).HasAttribute("disabled").Should().BeFalse());
        Reintentar(cut).Click();

        cut.WaitForAssertion(() => cut.FindAll("[data-decision]").Should().HaveCount(ObtenerVeredictosSinAplicarInboundQuery.Tramo + 1));
        cut.Find(".dsa").TextContent.Should().NotContain("No se han podido leer");
    }

    [Fact]
    public void Al_llegar_al_tope_no_se_piden_mas_decisiones_y_se_dice_cuantas_se_ven()
    {
        _mediador.SinAplicar.Add(SinAplicar());
        _mediador.TotalSinAplicar = 501;
        var cut = Render<DocumentosPorValidar>();

        for (var tramo = 1; tramo < ObtenerVeredictosSinAplicarInboundQuery.MaximoTramos; tramo++)
        {
            VerMas(cut).Single().Click();
            cut.WaitForAssertion(() => _mediador.LecturasSinAplicar.Should().Be(tramo + 1));
        }

        cut.WaitForAssertion(() => VerMas(cut).Should().BeEmpty());
        cut.Find(".dsa [role=status]").TextContent.Should().Contain("Se muestran las 1 más antiguas.");
    }

    private static AngleSharp.Dom.IElement Reintentar(IRenderedComponent<DocumentosPorValidar> cut) =>
        cut.FindAll(".dsa button").Single(b => b.TextContent.Trim() == "Reintentar");

    private static IEnumerable<AngleSharp.Dom.IElement> VerMas(IRenderedComponent<DocumentosPorValidar> cut) =>
        cut.FindAll(".dsa button").Where(b => b.TextContent.Trim() == "Ver más decisiones");

    [Theory]
    [InlineData(CierreVeredictoInbound.Aplicado, "La decisión ya se podía aplicar y se ha aplicado.")]
    [InlineData(CierreVeredictoInbound.Cerrado, "Decisión cerrada sin aplicar.")]
    [InlineData(CierreVeredictoInbound.CerradoSinAutorizacion, "Decisión cerrada. La autorización para leer el documento no está vigente.")]
    [InlineData(CierreVeredictoInbound.CerradoSinArchivo,
        "Decisión cerrada. El archivo no se ha podido leer o guardar. Si al abrir el documento tampoco se ve, pide a la Empresa contratista que lo vuelva a subir.")]
    public void Cerrar_una_decision_pide_confirmacion_dice_en_que_quedo_y_relee_la_cola(CierreVeredictoInbound cierre, string aviso)
    {
        var decision = SinAplicar();
        _mediador.SinAplicar.Add(decision);
        _mediador.RespuestaAlCerrar = Result.Exito(cierre);
        var cut = Render<DocumentosPorValidar>();

        cut.Find($"[data-decision='{decision.Id}'] button").Click();
        _mediador.Cerrados.Should().BeEmpty("falta confirmarlo");
        cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Cerrar sin aplicar").Click();

        _mediador.Cerrados.Should().Equal(decision.Id);
        Avisos.Should().Equal(aviso);
        cut.WaitForAssertion(() => cut.FindAll(".dsa").Should().BeEmpty());
        _mediador.Orden.Count(o => o == "Cola").Should().Be(2, "su documento puede haber vuelto a la cola");
    }

    [Fact]
    public void Dos_decisiones_seguidas_sobre_lo_mismo_se_distinguen_en_la_lista_y_al_confirmar()
    {
        var primera = SinAplicar();
        var segunda = primera with { Id = Guid.NewGuid(), RegistradoEnUtc = primera.RegistradoEnUtc.AddMilliseconds(700) };
        _mediador.SinAplicar.AddRange([primera, segunda]);
        var cut = Render<DecisionesSinAplicar>(p => p.Add(c => c.Lectura, 1));

        cut.FindAll("[data-decision]").Select(f => f.TextContent).Should().OnlyHaveUniqueItems();
        cut.FindAll("[data-decision] button").Select(b => b.GetAttribute("aria-label")).Should().OnlyHaveUniqueItems();
        var mensajes = new[] { primera, segunda }.Select(decision =>
        {
            cut.Find($"[data-decision='{decision.Id}'] button").Click();
            return cut.Find("[role=dialog]").TextContent;
        }).ToList();
        mensajes.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Una_decision_cerrada_deja_la_lista_aunque_no_se_relea_la_cola()
    {
        var (cerrada, otra) = (SinAplicar(), SinAplicar("Formación de prueba"));
        _mediador.SinAplicar.AddRange([cerrada, otra]);
        var cut = Render<DecisionesSinAplicar>(p => p.Add(c => c.Lectura, 1));

        Confirmar(cut, cerrada.Id);

        cut.FindAll("[data-decision]").Should().ContainSingle().Which.GetAttribute("data-decision").Should().Be(otra.Id.ToString());
        cut.Find(".dsa-titulo").TextContent.Should().Be("1 decisión sin aplicar");
    }

    public static TheoryData<Error, string> MotivosDeNoCerrar => new()
    {
        { VeredictoInboundErrores.SubidoPorQuienCierra, "Este documento lo subiste tú: la decisión la cierra otra persona." },
        {
            VeredictoInboundErrores.CierraQuienValidoOAdministrador,
            "La autorización para leer este documento ya no está vigente. La decisión solo la puede cerrar quien lo validó o un Administrador."
        },
        { VeredictoInboundErrores.NoSePuedeCerrar, "Esta decisión no se puede cerrar ahora. Si sigue así, avisa a Soporte TALVEG." },
        { VeredictoInboundErrores.NoEncontrado, "Esta decisión ya no está pendiente o ya no llevas ese Centro." }
    };

    [Theory]
    [MemberData(nameof(MotivosDeNoCerrar))]
    public void Si_el_servidor_no_la_cierra_se_dice_por_que_y_la_decision_sigue(Error error, string aviso)
    {
        var decision = SinAplicar();
        _mediador.SinAplicar.Add(decision);
        _mediador.RespuestaAlCerrar = Result.Fallo<CierreVeredictoInbound>(error);
        var cut = Render<DocumentosPorValidar>();

        Confirmar(cut, decision.Id);

        Avisos.Should().Equal(aviso);
        cut.WaitForAssertion(() => cut.FindAll($"[data-decision='{decision.Id}']").Should().ContainSingle());
    }

    [Theory]
    [InlineData(EstadoVeredictoInbound.Descartado, "Decisión cerrada sin aplicar.")]
    [InlineData(EstadoVeredictoInbound.Materializado, "La decisión ya se podía aplicar y se ha aplicado.")]
    [InlineData(EstadoVeredictoInbound.EnVentana, "No se ha podido cerrar la decisión. Vuelve a intentarlo.")]
    [InlineData(null, "No hemos podido comprobar si la decisión se cerró. Actualiza la lista antes de repetirlo.")]
    public void Si_se_pierde_la_respuesta_al_cerrar_lo_que_se_dice_sale_del_estado_guardado(EstadoVeredictoInbound? guardado, string aviso)
    {
        var decision = SinAplicar();
        _mediador.SinAplicar.Add(decision);
        if (guardado is { } estado) _mediador.Estados[decision.Id] = estado;
        _mediador.FalloAlCerrar = new IOException("La base no responde.");
        var cut = Render<DocumentosPorValidar>();

        Confirmar(cut, decision.Id);

        Avisos.Should().Equal(aviso);
    }

    [Fact]
    public void Si_no_se_leen_las_decisiones_sin_aplicar_se_dice_y_se_puede_reintentar()
    {
        _mediador.SinAplicar.Add(SinAplicar());
        _mediador.FalloSinAplicar = new IOException("La base no responde.");
        var cut = Render<DocumentosPorValidar>();

        cut.Find(".dsa").TextContent.Should().Contain("No se han podido leer las decisiones sin aplicar.");
        cut.FindAll("tr[data-documento]").Should().HaveCount(2, "la cola no depende de ellas");
        _mediador.FalloSinAplicar = null;
        cut.Find(".dsa button").Click();

        cut.WaitForAssertion(() => cut.FindAll("[data-decision]").Should().ContainSingle());
    }

    [Fact]
    public async Task Con_la_validacion_apagada_no_se_leen_ni_se_cierran_decisiones()
    {
        _opciones.Habilitado = false;
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();

        (await servicio.ObtenerSinAplicarAsync()).Valor.Should().BeNull();
        (await servicio.CerrarSinAplicarAsync(Guid.NewGuid())).Valor.Should().BeNull();

        _mediador.LecturasSinAplicar.Should().Be(0);
        _mediador.Cerrados.Should().BeEmpty();
    }
}
