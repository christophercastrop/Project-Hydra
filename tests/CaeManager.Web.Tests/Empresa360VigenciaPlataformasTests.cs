using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Documentos.Queries.ObtenerAcreditacionesPorProveedor;
using CaeManager.Application.Documentos.DocumentacionBase;
using CaeManager.Application.Empresas.Queries.ObtenerVigenciaEmpresa;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Web.Features.Empresas.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>Pestañas «Vigencia» y «Plataformas» de Empresa 360: lo que la maqueta pide y la regla de cada celda.</summary>
public class Empresa360VigenciaPlataformasTests : BunitContext
{
    private static readonly Guid EmpresaId = Guid.NewGuid();
    private static readonly Guid C1 = Guid.NewGuid();
    private static readonly Guid C2 = Guid.NewGuid();
    private static readonly Guid TipoReco = Guid.NewGuid();
    private static readonly Guid TipoArt19 = Guid.NewGuid();
    private static readonly Guid TipoAltura = Guid.NewGuid();
    private static readonly Guid TipoCarretilla = Guid.NewGuid();

    private sealed class MediadorFalso(Func<object, object?> responder) : IMediator
    {
        public ListaSegura<object> Enviadas { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            return Task.FromResult((TResponse)responder(request)!);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }

    private MediadorFalso Registrar(Func<object, object?> responder)
    {
        var mediador = new MediadorFalso(responder);
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddLocalization();
        return mediador;
    }

    // ── Vigencia ──────────────────────────────────────────────────────────

    private static VigenciaCeldaDto Celda(EstadoCeldaVigencia estado, int? diasHastaVencer, Guid[] exigidaPor, int mesesVigencia = 12) =>
        estado is EstadoCeldaVigencia.Falta or EstadoCeldaVigencia.NoAplica
            ? new VigenciaCeldaDto(estado, null, null, null, exigidaPor)
            : new VigenciaCeldaDto(estado, Guid.NewGuid(),
                DiaDeNegocio.Hoy().AddDays(diasHastaVencer ?? 400), DiaDeNegocio.Hoy().AddDays(diasHastaVencer ?? 400).AddMonths(-mesesVigencia), exigidaPor);

    private static VigenciaEmpresaDto DatosDeVigencia()
    {
        var columnas = new List<VigenciaColumnaDto>
        {
            new(TipoReco, "Reconocimiento médico", TipoDocumentoBase.AptitudMedica, GrupoColumnaVigencia.Basicos, 12,
                [new(C1, 12), new(C2, 12)]),
            new(TipoArt19, "Formación Art 19", TipoDocumentoBase.FormacionArt19, GrupoColumnaVigencia.Basicos, 48,
                [new(C1, 48), new(C2, 36)]),
            new(TipoAltura, "Trabajos en altura", null, GrupoColumnaVigencia.Formacion, 60, [new(C1, 60)]),
            new(TipoCarretilla, "Carretilla elevadora", null, GrupoColumnaVigencia.Opcional, 60, [])
        };
        var filas = new List<VigenciaFilaDto>
        {
            new(Guid.NewGuid(), "Ana Goikoetxea", "Soldador", null, "Bilbao", [C1],
            [
                Celda(EstadoCeldaVigencia.Vigente, 300, [C1]),
                Celda(EstadoCeldaVigencia.Falta, null, [C1]),
                Celda(EstadoCeldaVigencia.Vencido, -20, [C1], 60),
                Celda(EstadoCeldaVigencia.Vigente, 500, [], 60)
            ]),
            new(Guid.NewGuid(), "Berta Lasa", "Peón", null, "Zaragoza", [C2],
            [
                Celda(EstadoCeldaVigencia.PorVencer, 10, [C2]),
                Celda(EstadoCeldaVigencia.Vigente, 700, [C2], 36),
                Celda(EstadoCeldaVigencia.NoAplica, null, []),
                Celda(EstadoCeldaVigencia.NoAplica, null, [])
            ]),
            new(Guid.NewGuid(), "Carla Pardo", "Soldador", null, "Bilbao", [C1],
            [
                Celda(EstadoCeldaVigencia.Vigente, 300, [C1]),
                Celda(EstadoCeldaVigencia.Vigente, 900, [C1], 48),
                Celda(EstadoCeldaVigencia.Vigente, 800, [C1], 60),
                Celda(EstadoCeldaVigencia.NoAplica, null, [])
            ])
        };
        return new VigenciaEmpresaDto(
            [new(C1, "Planta Zaragoza", "Refrielectric S.A."), new(C2, "Taller Berriz", "Talleres Berriz Coop.")],
            columnas, filas, 30);
    }

    private IRenderedComponent<PestanaVigenciaEmpresa> RenderizarVigencia(VigenciaEmpresaDto? datos = null)
    {
        Registrar(q => q is ObtenerVigenciaEmpresaQuery ? datos ?? DatosDeVigencia() : throw new NotSupportedException(q.GetType().Name));
        var cut = Render<PestanaVigenciaEmpresa>(p => p.Add(x => x.EmpresaId, EmpresaId));
        cut.WaitForAssertion(() => cut.FindAll("[aria-busy=true]").Should().BeEmpty());
        return cut;
    }

    private static List<string> Nombres(IRenderedComponent<PestanaVigenciaEmpresa> cut) =>
        cut.FindAll(".vigencia-trabajador-nombre").Select(a => a.TextContent.Trim()).ToList();

    [Fact]
    public void Vigencia_pide_la_matriz_de_la_Empresa_y_pinta_cabeceras_grupos_y_estados()
    {
        var cut = RenderizarVigencia();

        cut.FindAll(".vigencia-grupo").Select(g => g.TextContent.Trim()).Should().Equal("Básicos", "Formación exigida", "Opcional");
        cut.FindAll(".vigencia-columna-nombre").Select(c => c.TextContent.Trim())
            .Should().Equal("Reco. médico", "Art. 19", "Trabajos en altura", "Carretilla elevadora");
        // Todos los Centros: manda la periodicidad más corta que pide alguno (Art. 19: 36 meses del Taller Berriz).
        cut.FindAll(".vigencia-columna-vigencia").Select(c => c.TextContent.Trim()).Should().Equal("máx. 1 año", "máx. 3 años", "máx. 5 años", "5 años");
        cut.FindAll(".vigencia-columna-vigencia")[3].GetAttribute("title").Should().Be("Vigencia propia del tipo de documento: 5 años. Ningún Centro lo exige");
        cut.FindAll(".vigencia-columna-vigencia")[1].GetAttribute("title").Should().Contain("Talleres Berriz Coop. › Taller Berriz");
        Nombres(cut).Should().Equal("Ana Goikoetxea", "Berta Lasa", "Carla Pardo");

        var filaAna = cut.FindAll("[data-fila]")[0];
        filaAna.QuerySelectorAll(".vigencia-celda").Select(c => c.GetAttribute("data-estado"))
            .Should().Equal("vigente", "falta", "vencido", "opcional");
        filaAna.QuerySelectorAll(".vigencia-celda")[1].TextContent.Trim().Should().Be("Falta");
        var filaBerta = cut.FindAll("[data-fila]")[1];
        filaBerta.QuerySelectorAll(".vigencia-celda").Select(c => c.GetAttribute("data-estado"))
            .Should().Equal("por-vencer", "vigente", "no-aplica", "no-aplica");
        filaBerta.QuerySelectorAll(".vigencia-celda")[2].TextContent.Trim().Should().Be("–");
    }

    [Theory]
    [InlineData(EstadoCeldaVigencia.SinConfirmar, true, "Sin confirmar", "Sin confirmar")]
    [InlineData(EstadoCeldaVigencia.SinConfirmar, false, "Sin confirmar", "Opcional, sin confirmar")]
    [InlineData(EstadoCeldaVigencia.Vigente, true, "Vigente", "Vigente")]
    public void Vigencia_una_celda_sin_fecha_distingue_la_que_esta_sin_confirmar(
        EstadoCeldaVigencia estado, bool exigida, string texto, string nombreAccesible)
    {
        var datos = DatosDeVigencia();
        var celdas = datos.Filas[0].Celdas.ToList();
        celdas[0] = new VigenciaCeldaDto(estado, Guid.NewGuid(), null, null, exigida ? [C1] : []);
        // Sin periodicidad propia del Centro, que pondría una fecha.
        var cut = RenderizarVigencia(datos with
        {
            Columnas = [datos.Columnas[0] with { ExigidoPor = [new(C1, null)] }, .. datos.Columnas.Skip(1)],
            Filas = [datos.Filas[0] with { Celdas = celdas }],
        });

        var celda = cut.FindAll(".vigencia-celda")[0];
        celda.TextContent.Trim().Should().Be(texto);
        celda.GetAttribute("aria-label").Should().EndWith($" · {nombreAccesible}");
    }

    [Fact]
    public void Vigencia_la_cabecera_rotula_la_periodicidad_mas_corta_como_tope_y_nombra_solo_al_Centro_que_la_pide()
    {
        var cabecera = CabeceraDeReconocimiento(new(C1, 12), new(C2, 24));

        cabecera.TextContent.Trim().Should().Be("máx. 1 año");
        cabecera.GetAttribute("title").Should().Be(
            "Como máximo 1 año desde la emisión. Lo pide Refrielectric S.A. › Planta Zaragoza. Vigencia propia del tipo de documento: 1 año");
    }

    [Fact]
    public void Vigencia_la_cabecera_no_atribuye_al_Centro_la_vigencia_del_tipo_aunque_su_tope_sea_mas_largo()
    {
        // El tipo no vence solo: sus 12 meses son orientativos y un documento con fecha manual puede durar más, así que el tope
        // son los 24 que fija Taller Berriz. Si el tipo vence solo, manda el menor (prueba siguiente).
        var cabecera = CabeceraDeReconocimiento(new(C1, null), new(C2, 24));

        cabecera.TextContent.Trim().Should().Be("máx. 2 años");
        cabecera.GetAttribute("title").Should().Be(
            "Como máximo 2 años desde la emisión. Lo pide Talleres Berriz Coop. › Taller Berriz. Vigencia propia del tipo de documento: 1 año");
    }

    [Theory]
    [InlineData(24, "1 año", "Vigencia propia del tipo de documento: 1 año")]
    [InlineData(12, "máx. 1 año",
        "Como máximo 1 año desde la emisión. Lo pide Talleres Berriz Coop. › Taller Berriz. Vigencia propia del tipo de documento: 1 año")]
    [InlineData(6, "máx. 6 meses",
        "Como máximo 6 meses desde la emisión. Lo pide Talleres Berriz Coop. › Taller Berriz. Vigencia propia del tipo de documento: 1 año")]
    public void Vigencia_la_cabecera_de_un_tipo_que_vence_solo_rotula_el_menor_entre_el_tipo_y_el_Centro(int mesesDelCentro, string texto, string explicacion)
    {
        // El tipo vence solo a los 12 meses de la emisión: un tope de 24 no se puede alcanzar.
        var cabecera = CabeceraDeTipoQueVenceSolo(new(C1, null), new(C2, mesesDelCentro));

        cabecera.TextContent.Trim().Should().Be(texto);
        cabecera.GetAttribute("title").Should().Be(explicacion);
    }

    [Fact]
    public void Vigencia_la_cabecera_es_la_propia_del_tipo_si_ningun_Centro_impone_periodicidad()
    {
        var cabecera = CabeceraDeReconocimiento(new(C1, null), new(C2, null));

        cabecera.TextContent.Trim().Should().Be("1 año");
        cabecera.GetAttribute("title").Should().Be("Vigencia propia del tipo de documento: 1 año");
    }

    private IElement CabeceraDeReconocimiento(params VigenciaExigenciaCentroDto[] exigidoPor) =>
        PintarCabecera(tipoVenceSolo: false, exigidoPor);

    private IElement CabeceraDeTipoQueVenceSolo(params VigenciaExigenciaCentroDto[] exigidoPor) =>
        PintarCabecera(tipoVenceSolo: true, exigidoPor);

    private IElement PintarCabecera(bool tipoVenceSolo, VigenciaExigenciaCentroDto[] exigidoPor)
    {
        var datos = DatosDeVigencia();
        var columna = datos.Columnas[0] with { ExigidoPor = exigidoPor, FijaVigenciaDesdeLaEmision = tipoVenceSolo };
        var cut = RenderizarVigencia(datos with { Columnas = [columna, .. datos.Columnas.Skip(1)] });
        return cut.FindAll(".vigencia-columna-vigencia")[0];
    }

    [Fact]
    public void Vigencia_la_celda_es_un_enlace_a_la_documentacion_del_Trabajador_y_la_que_no_aplica_no_lo_es()
    {
        var cut = RenderizarVigencia();
        var filaBerta = cut.FindAll("[data-fila]")[1];

        filaBerta.QuerySelectorAll("a.vigencia-celda")[0].GetAttribute("href").Should().EndWith("?pestana=documentacion").And.Contain("/trabajadores/");
        filaBerta.QuerySelectorAll("a.vigencia-celda").Should().HaveCount(2, "las dos celdas «no aplica» no son enlaces");
    }

    [Fact]
    public async Task Vigencia_los_chips_cuentan_y_filtran_Trabajadores_con_problemas_y_por_vencer()
    {
        var cut = RenderizarVigencia();

        var chips = cut.FindAll(".vigencia-chip");
        chips[0].TextContent.Trim().Should().Be("Solo con problemas · 2");
        chips[1].TextContent.Trim().Should().Be("Vence en 30 días · 1");

        await chips[0].ClickAsync(new MouseEventArgs());
        Nombres(cut).Should().Equal("Ana Goikoetxea", "Berta Lasa");

        await cut.FindAll(".vigencia-chip")[1].ClickAsync(new MouseEventArgs());
        Nombres(cut).Should().Equal("Berta Lasa");
    }

    [Fact]
    public void Vigencia_con_un_Centro_elegido_solo_salen_sus_Trabajadores_y_las_columnas_que_exige_con_su_vigencia()
    {
        var cut = RenderizarVigencia();

        cut.Find("select[aria-label=Centro]").Change(C1.ToString());

        Nombres(cut).Should().Equal("Ana Goikoetxea", "Carla Pardo");
        cut.FindAll(".vigencia-columna-nombre").Select(c => c.TextContent.Trim()).Should().Equal("Reco. médico", "Art. 19", "Trabajos en altura");
        cut.FindAll(".vigencia-columna-vigencia").Select(c => c.TextContent.Trim()).Should().Equal("máx. 1 año", "máx. 4 años", "máx. 5 años");
    }

    [Fact]
    public void Vigencia_ordena_por_delegacion_y_pagina_con_el_tamano_elegido()
    {
        var cut = RenderizarVigencia();

        cut.Find("label.vigencia-ordenar select").Change("delegacion-empresa");
        Nombres(cut).Should().Equal("Ana Goikoetxea", "Carla Pardo", "Berta Lasa");

        cut.FindAll(".vigencia-tamanos button").Single(b => b.TextContent.Trim() == "10").GetAttribute("aria-pressed").Should().Be("true");
        cut.Find(".vigencia-pie").TextContent.Should().Contain("Mostrando 1–3 de 3");
    }

    [Fact]
    public async Task Vigencia_el_selector_de_fecha_cambia_vencimiento_por_emision()
    {
        using var reloj = RelojDePrueba.FijarEn(DateTimeOffset.UtcNow);
        var cut = RenderizarVigencia();
        var vencimientoCarla = cut.FindAll("[data-fila]")[2].QuerySelectorAll(".vigencia-celda")[0].TextContent.Trim();

        await cut.FindAll(".vigencia-segmento button").Single(b => b.TextContent.Trim() == "Emisión").ClickAsync(new MouseEventArgs());

        var emisionCarla = cut.FindAll("[data-fila]")[2].QuerySelectorAll(".vigencia-celda")[0].TextContent.Trim();
        emisionCarla.Should().NotBe(vencimientoCarla);
        emisionCarla.Should().Be(DiaDeNegocio.Hoy().AddDays(300).AddMonths(-12).ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Vigencia_sin_Trabajadores_dice_que_no_hay_nada_que_medir()
    {
        var cut = RenderizarVigencia(VigenciaEmpresaDto.Vacia());

        cut.Markup.Should().Contain("Sin Trabajadores");
        cut.FindAll(".vigencia-celda").Should().BeEmpty();
    }

    // ── Plataformas ───────────────────────────────────────────────────────

    private static AcreditacionDrillDownDto Documento(string tipo, EstadoAcreditacion estado, Guid centroId, string centro, string? motivo = null) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "Obras y Estructuras del Ebro S.L.", tipo, estado, motivo, EmpresaId: EmpresaId, CentroId: centroId, CentroNombre: centro);

    private (MediadorFalso Mediador, IRenderedComponent<PestanaPlataformasEmpresa> Cut) RenderizarPlataformas(bool todoValidado = false) =>
        RenderizarPlataformas(DatosDePlataformas(todoValidado));

    private (MediadorFalso Mediador, IRenderedComponent<PestanaPlataformasEmpresa> Cut) RenderizarPlataformas(IReadOnlyList<ProveedorAcreditacionesDto> datos)
    {
        var mediador = Registrar(q => q is ObtenerAcreditacionesPorProveedorQuery ? datos : throw new NotSupportedException(q.GetType().Name));
        var cut = Render<PestanaPlataformasEmpresa>(p => p.Add(x => x.EmpresaId, EmpresaId));
        cut.WaitForAssertion(() => cut.FindAll("[aria-busy=true]").Should().BeEmpty());
        return (mediador, cut);
    }

    private static IReadOnlyList<ProveedorAcreditacionesDto> DatosDePlataformas(bool todoValidado) =>
            [
                new(Guid.NewGuid(), "Nalanda", "NALANDA",
                [
                    new ClienteAcreditacionesDto(Guid.NewGuid(), "Refrielectric S.A.",
                    [
                        Documento("Plan de prevención", todoValidado ? EstadoAcreditacion.Aceptada : EstadoAcreditacion.PendienteDeSubir, C1, "Planta Zaragoza"),
                        Documento("Relación nominal de trabajadores (RNT)", todoValidado ? EstadoAcreditacion.Aceptada : EstadoAcreditacion.Rechazada, C1, "Planta Zaragoza", "Falta la firma"),
                        Documento("Seguro de responsabilidad civil", EstadoAcreditacion.Aceptada, C1, "Planta Zaragoza")
                    ])
                ]),
                new(Guid.NewGuid(), "CTAIMA", "CTAIMA",
                [
                    new ClienteAcreditacionesDto(Guid.NewGuid(), "Talleres Berriz Coop.",
                    [
                        Documento("Certificado de estar al corriente con la TGSS", EstadoAcreditacion.Aceptada, C2, "Taller Berriz"),
                        Documento("Recibo del seguro", todoValidado ? EstadoAcreditacion.Aceptada : EstadoAcreditacion.Subida, C2, "Taller Berriz")
                    ])
                ])
            ];

    [Fact]
    public void Plataformas_pide_solo_los_documentos_de_esta_Empresa_con_aceptadas_y_subidas()
    {
        var (mediador, _) = RenderizarPlataformas();

        var consulta = mediador.Enviadas.OfType<ObtenerAcreditacionesPorProveedorQuery>().Should().ContainSingle().Subject;
        consulta.SoloDocumentosDeEmpresaId.Should().Be(EmpresaId);
        consulta.IncluirAceptadas.Should().BeTrue();
        consulta.IncluirSubidas.Should().BeTrue();
    }

    [Fact]
    public async Task Plataformas_por_defecto_solo_incidencias_agrupadas_por_Cliente_y_Centro_con_estado_y_motivo()
    {
        var (_, cut) = RenderizarPlataformas();

        // Los chips son los de las demás fichas 360 (FiltroEstadosMultiple): «Todo» primero y «Solo incidencias» marcado.
        var chips = cut.FindAll(".filtro-estados-opcion");
        Texto(chips[0]).Should().Be("Todo · 5");
        Texto(chips[1]).Should().Be("Solo incidencias · 3");
        chips[1].GetAttribute("aria-pressed").Should().Be("true");
        cut.FindAll("select").Should().BeEmpty();

        cut.FindAll("li.plataformas-grupo").Should().HaveCount(2);
        var grupoZaragoza = cut.FindAll("li.plataformas-grupo")[0];
        grupoZaragoza.TextContent.Should().Contain("Refrielectric S.A.").And.Contain("Planta Zaragoza").And.Contain("Plataforma Nalanda · 2 incidencias");
        grupoZaragoza.QuerySelector("a.boton")!.GetAttribute("href").Should().Be($"/centros/{C1}");

        // Del peor al mejor dentro de cada grupo: Rechazado, Pendiente de subir; y el de Berriz, Pendiente de validación.
        var filas = cut.FindAll("li.fila-relacion");
        filas.Select(f => Texto(f.QuerySelector(".fila-relacion-nombre")!))
            .Should().Equal("Relación nominal de trabajadores (RNT)", "Plan de prevención", "Recibo del seguro");
        filas[0].TextContent.Should().Contain("Rechazado").And.Contain("Falta la firma");
        filas[2].TextContent.Should().Contain("Pendiente de validación");
        filas.Should().OnlyContain(f => f.HasAttribute("data-tono"), "toda incidencia tiñe su fila");

        await chips[0].ClickAsync(new MouseEventArgs());

        cut.FindAll("li.fila-relacion").Should().HaveCount(5);
        cut.FindAll("li.fila-relacion").Count(f => !f.HasAttribute("data-tono")).Should().Be(2, "lo validado no se tiñe");
    }

    [Fact]
    public void Plataformas_sin_incidencias_dice_que_todo_esta_validado()
    {
        var (_, cut) = RenderizarPlataformas(todoValidado: true);

        cut.Markup.Should().Contain("Sin incidencias en plataformas");
        cut.FindAll("li.fila-relacion").Should().BeEmpty();
        Texto(cut.FindAll(".filtro-estados-opcion")[0]).Should().Be("Todo · 5");
    }

    // ── Revisión de la PR: regla del dominio, accesibilidad y estados ─────

    private static AcreditacionDrillDownDto Vencida(string tipo, Guid centroId, string centro, DateOnly vencio) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "Obras y Estructuras del Ebro S.L.", tipo, EstadoAcreditacion.Aceptada, null,
            EmpresaId: EmpresaId, CentroId: centroId, CentroNombre: centro,
            EstadoVigencia: EstadoVigenciaEnPlataforma.VenceEnFecha, FechaVencimientoEnPlataforma: vencio, VencidaEnPlataforma: true);

    private static string Texto(AngleSharp.Dom.IElement elemento) => System.Text.RegularExpressions.Regex.Replace(elemento.TextContent, @"\s+", " ").Trim();

    private static IReadOnlyList<ProveedorAcreditacionesDto> UnProveedor(params AcreditacionDrillDownDto[] documentos) =>
        [new(Guid.NewGuid(), "Nalanda", "NALANDA", [new ClienteAcreditacionesDto(Guid.NewGuid(), "Refrielectric S.A.", documentos)])];

    [Fact]
    public void Plataformas_un_documento_aceptado_pero_vencido_en_la_plataforma_es_una_incidencia_no_un_validado()
    {
        var vencio = DiaDeNegocio.Hoy().AddDays(-3);
        var (_, cut) = RenderizarPlataformas(UnProveedor(
            Vencida("Seguro de responsabilidad civil", C1, "Planta Zaragoza", vencio),
            Documento("Plan de prevención", EstadoAcreditacion.Aceptada, C1, "Planta Zaragoza")));

        Texto(cut.FindAll(".filtro-estados-opcion")[1]).Should().Be("Solo incidencias · 1");
        var fila = cut.FindAll("li.fila-relacion").Should().ContainSingle().Subject;
        Texto(fila.QuerySelector(".fila-relacion-estado")!).Should().Be("Vencido en plataforma");
        fila.TextContent.Should().Contain("Vencido en plataforma").And.Contain($"Vencido el {vencio:dd/MM/yyyy}").And.NotContain("Validado");
        cut.Markup.Should().NotContain("Sin incidencias en plataformas");
        cut.Find(".plataformas-grupo-titulo").TextContent.Should().Contain("1 incidencia");
    }

    [Fact]
    public void Plataformas_un_documento_repetido_bajo_la_misma_plataforma_y_Centro_sale_una_vez_con_el_peor_estado()
    {
        var (_, cut) = RenderizarPlataformas(UnProveedor(
            Documento("Plan de prevención", EstadoAcreditacion.Aceptada, C1, "Planta Zaragoza"),
            Documento("Plan de prevención", EstadoAcreditacion.Rechazada, C1, "Planta Zaragoza", "Sin firma")));

        Texto(cut.FindAll(".filtro-estados-opcion")[0]).Should().Be("Todo · 1");
        var fila = cut.FindAll("li.fila-relacion").Should().ContainSingle().Subject;
        Texto(fila.QuerySelector(".fila-relacion-estado")!).Should().Be("Rechazado");
    }

    [Fact]
    public void Plataformas_sin_datos_no_afirma_que_no_haya_documentacion_porque_puede_ser_el_alcance()
    {
        var (_, cut) = RenderizarPlataformas([]);

        cut.Markup.Should().Contain("Sin documentación en plataformas");
        cut.Find("[data-nota=alcance]").TextContent.Should().Contain("puede deberse a tus permisos de acceso");
        cut.Find("[data-pieza=plataformas-empresa] .tarjeta, [data-pieza=plataformas-empresa] [data-pieza=tarjeta]").TextContent
            .Should().Contain("Sin documentación en plataformas", "el estado vacío va dentro de la tarjeta, no suelto en la pestaña");
    }

    [Fact]
    public void Vigencia_el_selector_de_Centro_no_ofrece_un_Centro_que_no_exige_nada()
    {
        var datos = DatosDeVigencia();
        var sinGestion = Guid.NewGuid();
        datos = datos with { Centros = [.. datos.Centros, new VigenciaCentroDto(sinGestion, "Almacén sin gestión", "Refrielectric S.A.")] };

        var cut = RenderizarVigencia(datos);

        cut.FindAll("select[aria-label=Centro] option").Select(o => o.TextContent.Trim())
            .Should().Equal("Todos los Centros", "Planta Zaragoza", "Taller Berriz");
    }

    [Fact]
    public void Vigencia_sin_columnas_dice_que_no_hay_documentacion_exigida_en_vez_de_filas_vacias()
    {
        var datos = DatosDeVigencia();

        var cut = RenderizarVigencia(datos with { Columnas = [], Filas = [.. datos.Filas.Select(f => f with { Celdas = [] })] });

        cut.Markup.Should().Contain("Sin documentación exigida");
        cut.FindAll(".vigencia-fila").Should().BeEmpty();
    }

    [Fact]
    public void Vigencia_un_mes_se_escribe_en_singular()
    {
        var datos = DatosDeVigencia();
        var columna = datos.Columnas[2] with { VigenciaMesesDelTipo = 1, ExigidoPor = [new(C1, 1)] };
        var cut = RenderizarVigencia(datos with { Columnas = [datos.Columnas[0], datos.Columnas[1], columna, datos.Columnas[3]] });

        cut.FindAll(".vigencia-columna-vigencia")[2].TextContent.Trim().Should().Be("máx. 1 mes");
    }

    [Fact]
    public void Vigencia_la_rejilla_es_una_tabla_accesible_y_el_estado_no_depende_solo_del_color()
    {
        var cut = RenderizarVigencia();

        cut.Find(".vigencia-rejilla").GetAttribute("role").Should().Be("table");
        cut.FindAll("[role=row]").Should().HaveCount(1 + 3, "la cabecera y una fila por Trabajador");
        cut.FindAll("[role=columnheader]").Should().HaveCount(1 + 4);
        cut.FindAll("[role=rowheader]").Should().HaveCount(3);
        cut.FindAll("[role=cell]").Should().HaveCount(3 * 4);
        // El nombre accesible de cada celda dice el estado con palabras.
        var filaAna = cut.FindAll("[data-fila]")[0];
        filaAna.QuerySelectorAll(".vigencia-celda")[2].GetAttribute("aria-label").Should().Contain("Vencido");
        filaAna.QuerySelectorAll(".vigencia-celda")[1].GetAttribute("aria-label").Should().Contain("sin registrar");
    }
}
