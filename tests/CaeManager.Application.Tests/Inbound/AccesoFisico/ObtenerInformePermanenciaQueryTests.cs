using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.AccesoFisico.Informes;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

/// <summary>
/// Informe de permanencia del Tenant TCE (AF-11): las definiciones de días, frecuencia y horas (DECISION_LOG, tarjeta 43) en
/// sus casos límite, que el resumen cuadra con la bitácora para el mismo filtro y la autorización (<c>LeerInbound</c> y
/// Asignación de Cartera). El universo y el emparejado los prueba <c>ObtenerBitacoraIngresosQueryTests</c>.
/// </summary>
public class ObtenerInformePermanenciaQueryTests
{
    // Lunes 2026-11-09 a domingo 2026-11-15: cinco días laborables.
    private static readonly DateOnly Lunes = new(2026, 11, 9);
    private static readonly DateOnly Domingo = Lunes.AddDays(6);

    private readonly Guid _tenantTec = Guid.NewGuid();
    private readonly Guid _ana = Guid.NewGuid();
    private readonly Guid _luis = Guid.NewGuid();
    private readonly Empresa _clienteA = Empresa.CrearComoCliente("Cliente empresarial A", "B10380186", false, null, null);
    private readonly Empresa _clienteB = Empresa.CrearComoCliente("Cliente empresarial B", "B10380210", false, null, null);
    private readonly Empresa _contratista = new("Montajes Moncayo S.L.", "B10380194");
    private readonly Empresa _otraContratista = new("Otra contratista S.L.", "B10380202");
    private readonly Centro _centroA;
    private readonly Centro _centroB;
    private readonly ContratoAcceso _contratoA;
    private readonly ContratoAcceso _contratoAOtra;
    private readonly ContratoAcceso _contratoB;

    private readonly List<RegistroAcceso> _registros = [];
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly EmpresasQueryContextFalso _empresas = new();

    public ObtenerInformePermanenciaQueryTests()
    {
        _centroA = new Centro(_clienteA.Id, _clienteA.Id, "Nave logística norte");
        _centroB = new Centro(_clienteB.Id, _clienteB.Id, "Planta sur");
        _contratoA = ContratoAcceso.Crear(_clienteA.Id, _centroA.Id, _contratista.Id, Lunes.AddDays(-30), null, null);
        _contratoAOtra = ContratoAcceso.Crear(_clienteA.Id, _centroA.Id, _otraContratista.Id, Lunes.AddDays(-30), null, null);
        _contratoB = ContratoAcceso.Crear(_clienteB.Id, _centroB.Id, _contratista.Id, Lunes.AddDays(-30), null, null);
        _contratos.ListaContratos.AddRange([_contratoA, _contratoAOtra, _contratoB]);
        _centros.ListaCentros.AddRange([_centroA, _centroB]);
        _empresas.ListaEmpresas.AddRange([_clienteA, _clienteB, _contratista, _otraContratista]);
    }

    [Fact]
    public async Task Varios_ingresos_el_mismo_dia_son_un_dia_y_suman_sus_horas()
    {
        Ingreso(_contratoA, _ana, A(Lunes, 8), A(Lunes, 10));
        Ingreso(_contratoA, _ana, A(Lunes, 14), A(Lunes, 17, 30));

        var informe = await Handler().Handle(new(Lunes, Domingo), CancellationToken.None);

        var ana = informe.PorTrabajador.Should().ContainSingle().Subject;
        ana.Dias.Should().Be(1);
        ana.Ingresos.Should().Be(2);
        ana.Permanencia.Should().Be(TimeSpan.FromHours(5.5));
        ana.Frecuencia.Should().Be(1m / 5);
        informe.DiasLaborables.Should().Be(5);
    }

    [Fact]
    public async Task Una_salida_al_dia_siguiente_cuenta_un_dia_el_de_la_entrada_y_todas_sus_horas()
    {
        Ingreso(_contratoA, _ana, A(Lunes, 22), A(Lunes.AddDays(1), 6));

        var informe = await Handler().Handle(new(Lunes, Domingo), CancellationToken.None);

        var ana = informe.PorTrabajador.Single();
        ana.Dias.Should().Be(1, "el día de negocio es el de la entrada, como en el filtro de fechas de la bitácora");
        ana.Permanencia.Should().Be(TimeSpan.FromHours(8));
    }

    [Fact]
    public async Task Una_salida_posterior_al_ultimo_dia_del_rango_sigue_cerrando_la_entrada_del_ultimo_dia()
    {
        Ingreso(_contratoA, _ana, A(Domingo, 22), A(Domingo.AddDays(1), 6));

        var informe = await Handler().Handle(new(Lunes, Domingo), CancellationToken.None);

        var ana = informe.PorTrabajador.Single();
        (ana.Dias, ana.IngresosSinSalida, ana.Permanencia).Should().Be((1, 0, TimeSpan.FromHours(8)),
            "el rango acota las entradas, no las salidas del emparejado");
    }

    [Fact]
    public async Task El_dia_se_cuenta_en_hora_peninsular_no_en_UTC()
    {
        // 00:30 de Madrid del martes es todavía lunes en UTC: el ingreso es del martes.
        Ingreso(_contratoA, _ana, A(Lunes.AddDays(1), 0, 30), A(Lunes.AddDays(1), 2));
        Ingreso(_contratoA, _ana, A(Lunes, 23, 30), A(Lunes.AddDays(1), 0, 15));

        var informe = await Handler().Handle(new(Lunes, Domingo), CancellationToken.None);

        informe.PorTrabajador.Single().Dias.Should().Be(2, "uno del lunes y otro del martes de Madrid");
    }

    [Fact]
    public async Task Los_ingresos_sin_salida_no_cuentan_ni_dias_ni_horas_y_se_anotan_aparte()
    {
        Ingreso(_contratoA, _ana, A(Lunes, 8), A(Lunes, 16));
        Ingreso(_contratoA, _ana, A(Lunes.AddDays(1), 8), null);
        Ingreso(_contratoA, _luis, A(Lunes, 9), null, "Luis Gil");

        var informe = await Handler().Handle(new(Lunes, Domingo), CancellationToken.None);

        var ana = informe.PorTrabajador.Single(t => t.Nombre == "Ana Pérez");
        (ana.Dias, ana.Ingresos, ana.IngresosSinSalida, ana.Permanencia).Should().Be((1, 1, 1, TimeSpan.FromHours(8)));
        var luis = informe.PorTrabajador.Single(t => t.Nombre == "Luis Gil");
        (luis.Dias, luis.Frecuencia, luis.Permanencia, luis.IngresosSinSalida).Should().Be((0, (decimal?)0m, TimeSpan.Zero, 1));
        informe.PorCentro.Single().Dias.Should().Be(1, "el martes de Ana quedó sin salida");
    }

    [Fact]
    public async Task La_frecuencia_es_dias_entre_dias_laborables_del_rango_y_no_existe_sin_laborables()
    {
        Ingreso(_contratoA, _ana, A(Lunes, 8), A(Lunes, 16));
        Ingreso(_contratoA, _ana, A(Lunes.AddDays(2), 8), A(Lunes.AddDays(2), 16));
        Ingreso(_contratoA, _ana, A(Lunes.AddDays(5), 8), A(Lunes.AddDays(5), 16));

        var semana = await Handler().Handle(new(Lunes, Domingo), CancellationToken.None);
        var finDeSemana = await Handler().Handle(new(Lunes.AddDays(5), Domingo), CancellationToken.None);

        semana.PorTrabajador.Single().Dias.Should().Be(3);
        semana.PorTrabajador.Single().Frecuencia.Should().Be(3m / 5, "un sábado con presencia suma a los días, no a los laborables");
        finDeSemana.DiasLaborables.Should().Be(0);
        finDeSemana.PorTrabajador.Single().Frecuencia.Should().BeNull();
    }

    [Fact]
    public async Task Una_semana_entera_con_presencia_son_siete_dias_entre_cinco_laborables_y_la_frecuencia_pasa_de_uno()
    {
        // Fija la interpretación (a) de la tarjeta 43, aceptada (DECISION_LOG, 2026-11-24, «Tanda de decisiones pendientes»): con (b) días naturales saldría 1, y este test, en rojo.
        for (var dia = Lunes; dia <= Domingo; dia = dia.AddDays(1))
            Ingreso(_contratoA, _ana, A(dia, 8), A(dia, 12));

        var informe = await Handler().Handle(new(Lunes, Domingo), CancellationToken.None);

        var ana = informe.PorTrabajador.Single();
        (ana.Dias, informe.DiasLaborables, ana.Frecuencia).Should().Be((7, 5, (decimal?)(7m / 5)));
        informe.PorCentro.Single().Frecuencia.Should().Be(7m / 5);
        informe.PorEmpresaContratista.Single().Frecuencia.Should().Be(7m / 5);
    }

    [Fact]
    public async Task Por_Empresa_contratista_y_por_Centro_los_dias_son_los_distintos_con_presencia_y_las_horas_se_suman()
    {
        Ingreso(_contratoA, _ana, A(Lunes, 8), A(Lunes, 12));
        Ingreso(_contratoA, _luis, A(Lunes, 9), A(Lunes, 11), "Luis Gil");
        Ingreso(_contratoAOtra, _luis, A(Lunes.AddDays(1), 9), A(Lunes.AddDays(1), 10), "Luis Gil");
        Ingreso(_contratoB, _ana, A(Lunes.AddDays(2), 8), A(Lunes.AddDays(2), 9));

        var informe = await Handler().Handle(new(Lunes, Domingo), CancellationToken.None);

        var montajes = informe.PorEmpresaContratista.Single(e => e.Id == _contratista.Id);
        (montajes.Nombre, montajes.Dias, montajes.Ingresos, montajes.Permanencia)
            .Should().Be(("Montajes Moncayo S.L.", 2, 3, TimeSpan.FromHours(7)));
        informe.PorEmpresaContratista.Single(e => e.Id == _otraContratista.Id).Dias.Should().Be(1);
        var centroA = informe.PorCentro.Single(c => c.Id == _centroA.Id);
        (centroA.Nombre, centroA.Dias, centroA.Permanencia).Should().Be(("Nave logística norte", 2, TimeSpan.FromHours(7)));
        informe.PorCentro.Single(c => c.Id == _centroB.Id).Dias.Should().Be(1);
        informe.PorTrabajador.Single(t => t.Nombre == "Ana Pérez").Dias.Should().Be(2, "Ana en dos Centros cuenta sus dos días");
    }

    [Fact]
    public async Task Dos_Trabajadores_con_el_mismo_nombre_son_dos_filas_y_su_Id_no_sale()
    {
        Ingreso(_contratoA, Guid.NewGuid(), A(Lunes, 8), A(Lunes, 10));
        Ingreso(_contratoA, Guid.NewGuid(), A(Lunes, 8), A(Lunes, 11));

        var informe = await Handler().Handle(new(Lunes, Domingo), CancellationToken.None);

        informe.PorTrabajador.Should().HaveCount(2);
        informe.PorTrabajador.Should().OnlyContain(t => t.Id == null);
    }

    [Fact]
    public async Task Solo_quien_comparte_nombre_lleva_sus_Empresas_contratistas_y_sus_Centros()
    {
        Ingreso(_contratoA, _ana, A(Lunes, 8), A(Lunes, 10));
        Ingreso(_contratoB, _ana, A(Lunes, 11), A(Lunes, 12));
        Ingreso(_contratoAOtra, Guid.NewGuid(), A(Lunes, 8), A(Lunes, 16), "ANA PÉREZ");
        Ingreso(_contratoA, _luis, A(Lunes, 8), A(Lunes, 9), "Luis Gil");

        var informe = await Handler().Handle(new(Lunes, Domingo), CancellationToken.None);

        var propia = informe.PorTrabajador.Single(t => t.Permanencia == TimeSpan.FromHours(3)).Procedencia!;
        propia.EmpresasContratistas.Should().Equal("Montajes Moncayo S.L.");
        propia.Centros.Should().Equal("Nave logística norte", "Planta sur");
        var otra = informe.PorTrabajador.Single(t => t.Permanencia == TimeSpan.FromHours(8)).Procedencia!;
        otra.EmpresasContratistas.Should().Equal("Otra contratista S.L.");
        otra.Centros.Should().Equal("Nave logística norte");
        informe.PorTrabajador.Single(t => t.Nombre == "Luis Gil").Procedencia.Should().BeNull("nadie más se llama así");
        informe.PorEmpresaContratista.Concat(informe.PorCentro).Should().OnlyContain(r => r.Procedencia == null);
    }

    [Fact]
    public async Task Solo_quien_tampoco_se_distingue_por_su_procedencia_lleva_las_ultimas_cifras_de_su_documento()
    {
        Ingreso(_contratoA, _ana, A(Lunes, 5), A(Lunes, 6));
        var ana = Ingreso(_contratoA, _ana, A(Lunes, 8), A(Lunes, 10));
        var homonima = Ingreso(_contratoA, Guid.NewGuid(), A(Lunes, 8), A(Lunes, 16), "ANA PÉREZ");
        Ingreso(_contratoAOtra, Guid.NewGuid(), A(Lunes, 8), A(Lunes, 12), "Ana Pérez");
        Ingreso(_contratoA, _luis, A(Lunes, 8), A(Lunes, 9), "Luis Gil");
        var bitacora = new BitacoraAccesoQueryContextFalso(_registros, new()
        {
            [ana.CredencialId] = "12345678Z",
            [homonima.CredencialId] = "X-1234567-L",
        });

        var informe = await new ObtenerInformePermanenciaQueryHandler(bitacora, _contratos, _centros, _empresas,
            new AlcanceDatosServiceFalso(), new AutorizacionInboundQuePermite(), new UsuarioLecturaInboundFalso())
            .Handle(new(Lunes, Domingo), CancellationToken.None);

        string? Cifras(double horas) => informe.PorTrabajador.Single(t => t.Permanencia == TimeSpan.FromHours(horas)).Procedencia!.UltimasCifrasDocumento;
        Cifras(3).Should().Be("678");
        Cifras(8).Should().Be("567");
        Cifras(4).Should().BeNull("su Empresa contratista ya la distingue");
        informe.PorTrabajador.Single(t => t.Nombre == "Luis Gil").Procedencia.Should().BeNull();
        bitacora.DocumentosPedidos.Should().BeEquivalentTo([ana.CredencialId, homonima.CredencialId],
            "el documento de los demás no se lee");
    }

    [Fact]
    public async Task Dos_Empresas_contratistas_que_se_llaman_igual_no_distinguen_y_sin_documento_no_hay_cifras()
    {
        var tocaya = new Empresa("Montajes Moncayo S.L.", "B10380236");
        _empresas.ListaEmpresas.Add(tocaya);
        var contratoTocaya = ContratoAcceso.Crear(_clienteA.Id, _centroA.Id, tocaya.Id, Lunes.AddDays(-30), null, null);
        _contratos.ListaContratos.Add(contratoTocaya);
        var ana = Ingreso(_contratoA, _ana, A(Lunes, 8), A(Lunes, 10));
        Ingreso(contratoTocaya, Guid.NewGuid(), A(Lunes, 8), A(Lunes, 16));
        var bitacora = new BitacoraAccesoQueryContextFalso(_registros, new() { [ana.CredencialId] = "12345678Z" });

        var informe = await new ObtenerInformePermanenciaQueryHandler(bitacora, _contratos, _centros, _empresas,
            new AlcanceDatosServiceFalso(), new AutorizacionInboundQuePermite(), new UsuarioLecturaInboundFalso())
            .Handle(new(Lunes, Domingo), CancellationToken.None);

        informe.PorTrabajador.Select(t => t.Procedencia!.UltimasCifrasDocumento).Should().BeEquivalentTo(["678", null]);
        bitacora.DocumentosPedidos.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("12345678Z", "678")]
    [InlineData(" x-1234567-l ", "567")]
    [InlineData("AB12", null)]
    [InlineData("123", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Las_ultimas_cifras_no_llevan_letras_ni_dejan_ver_un_documento_entero(string? documento, string? esperado) =>
        ObtenerInformePermanenciaQueryHandler.UltimasCifras(documento).Should().Be(esperado);

    [Fact]
    public async Task El_dia_final_del_rango_cuenta_en_los_dias_laborables_y_en_los_ingresos()
    {
        var viernes = Lunes.AddDays(4);
        Ingreso(_contratoA, _ana, A(viernes, 8), A(viernes, 9));

        var hastaViernes = await Handler().Handle(new(Lunes, viernes), CancellationToken.None);
        var soloViernes = await Handler().Handle(new(viernes, viernes), CancellationToken.None);

        hastaViernes.DiasLaborables.Should().Be(5);
        hastaViernes.PorTrabajador.Single().Frecuencia.Should().Be(1m / 5);
        (soloViernes.DiasLaborables, soloViernes.PorTrabajador.Single().Frecuencia).Should().Be((1, (decimal?)1m));
    }

    [Fact]
    public async Task El_tope_de_rango_son_366_dias_y_un_dia_mas_recorta_el_inicio()
    {
        var justo = await Handler().Handle(new(Domingo.AddDays(-(ObtenerInformePermanenciaQueryHandler.DiasMaximos - 1)), Domingo), CancellationToken.None);
        var unoMas = await Handler().Handle(new(Domingo.AddDays(-ObtenerInformePermanenciaQueryHandler.DiasMaximos), Domingo), CancellationToken.None);

        justo.Desde.Should().Be(Domingo.AddDays(-365), "366 días caben");
        unoMas.Desde.Should().Be(Domingo.AddDays(-365), "367 días se recortan por el inicio");
    }

    [Fact]
    public async Task El_mismo_Id_de_Trabajador_en_dos_Tenants_TEC_son_dos_filas()
    {
        Ingreso(_contratoA, _ana, A(Lunes, 8), A(Lunes, 10));
        Ingreso(_contratoA, _ana, A(Lunes, 8), A(Lunes, 11), tenantTec: Guid.NewGuid());

        var informe = await Handler().Handle(new(Lunes, Domingo), CancellationToken.None);

        informe.PorTrabajador.Select(t => t.Permanencia).Should().BeEquivalentTo([TimeSpan.FromHours(2), TimeSpan.FromHours(3)]);
    }

    [Fact]
    public async Task Rango_y_filtros_de_Centro_y_Empresa_contratista_acotan_por_el_dia_de_la_entrada()
    {
        Ingreso(_contratoA, _ana, A(Lunes.AddDays(-1), 8), A(Lunes.AddDays(-1), 9));
        Ingreso(_contratoA, _ana, A(Lunes, 8), A(Lunes, 9));
        Ingreso(_contratoAOtra, _luis, A(Lunes, 8), A(Lunes, 9), "Luis Gil");
        Ingreso(_contratoB, _ana, A(Lunes, 8), A(Lunes, 9));
        Ingreso(_contratoA, _ana, A(Domingo.AddDays(1), 8), A(Domingo.AddDays(1), 9));

        var todos = await Handler().Handle(new(Lunes, Domingo), CancellationToken.None);
        var delCentro = await Handler().Handle(new(Lunes, Domingo, CentroId: _centroA.Id), CancellationToken.None);
        var deLaEmpresa = await Handler().Handle(new(Lunes, Domingo, EmpresaContratistaId: _contratista.Id), CancellationToken.None);

        todos.PorCentro.Sum(c => c.Ingresos).Should().Be(3, "fuera del rango, ni el día anterior ni el siguiente");
        delCentro.PorCentro.Single().Id.Should().Be(_centroA.Id);
        delCentro.PorCentro.Single().Ingresos.Should().Be(2);
        deLaEmpresa.PorEmpresaContratista.Single().Id.Should().Be(_contratista.Id);
        deLaEmpresa.PorEmpresaContratista.Single().Ingresos.Should().Be(2);
    }

    [Fact]
    public async Task Un_rango_al_reves_sale_vacio_y_uno_demasiado_largo_se_recorta_por_el_inicio()
    {
        Ingreso(_contratoA, _ana, A(Domingo, 8), A(Domingo, 9));
        Ingreso(_contratoA, _ana, A(Domingo.AddDays(-500), 8), A(Domingo.AddDays(-500), 9));

        var alReves = await Handler().Handle(new(Domingo, Lunes), CancellationToken.None);
        var largo = await Handler().Handle(new(Domingo.AddDays(-1000), Domingo), CancellationToken.None);

        alReves.PorTrabajador.Should().BeEmpty();
        var desdeEfectivo = Domingo.AddDays(-(ObtenerInformePermanenciaQueryHandler.DiasMaximos - 1));
        (largo.Hasta, largo.Desde).Should().Be((Domingo, desdeEfectivo));
        var ana = largo.PorTrabajador.Single();
        (ana.Dias, ana.Ingresos).Should().Be((1, 1), "el ingreso de hace 500 días queda fuera del rango recortado");
        largo.DiasLaborables.Should().Be(ObtenerInformePermanenciaQueryHandler.DiasLaborables(desdeEfectivo, Domingo),
            "los laborables son los del rango recortado, no los del pedido");
        ana.Frecuencia.Should().Be(ObtenerInformePermanenciaQueryHandler.CalcularFrecuencia(1, largo.DiasLaborables));
    }

    [Fact]
    public async Task El_resumen_cuadra_con_la_bitacora_para_el_mismo_filtro()
    {
        Ingreso(_contratoA, _ana, A(Lunes, 8), A(Lunes, 12));
        Ingreso(_contratoA, _luis, A(Lunes.AddDays(1), 8), null, "Luis Gil");
        Ingreso(_contratoAOtra, _luis, A(Lunes.AddDays(2), 8), A(Lunes.AddDays(3), 7), "Luis Gil");
        Ingreso(_contratoB, _ana, A(Lunes.AddDays(1), 8), A(Lunes.AddDays(1), 9));
        Ingreso(_contratoA, _ana, A(Domingo.AddDays(3), 8), A(Domingo.AddDays(3), 9));

        foreach (var centro in new Guid?[] { null, _centroA.Id })
        {
            var informe = await Handler().Handle(new(Lunes, Domingo, CentroId: centro), CancellationToken.None);
            var bitacora = await new ObtenerBitacoraIngresosQueryHandler(
                    Bitacora(), _contratos, _centros, _empresas, new AlcanceDatosServiceFalso(),
                    new AutorizacionInboundQuePermite(), new UsuarioLecturaInboundFalso())
                .Handle(new ObtenerBitacoraIngresosQuery(CentroId: centro, Desde: Lunes, Hasta: Domingo, TamanoPagina: 500), CancellationToken.None);
            var filas = bitacora.Ingresos.Elementos;

            foreach (var delCentro in informe.PorCentro)
                delCentro.Dias.Should().Be(
                    filas.Where(f => f.CentroId == delCentro.Id && f.SalidaUtc != null).Select(f => DiaDeNegocio.De(f.EntradaUtc)).Distinct().Count());

            foreach (var resumen in new[] { informe.PorTrabajador, informe.PorEmpresaContratista, informe.PorCentro })
            {
                resumen.Sum(r => r.Ingresos + r.IngresosSinSalida).Should().Be(bitacora.Ingresos.TotalElementos);
                resumen.Sum(r => r.IngresosSinSalida).Should().Be(bitacora.EntradasSinSalida);
                resumen.Aggregate(TimeSpan.Zero, (t, r) => t + r.Permanencia).Should().Be(
                    filas.Where(f => f.SalidaUtc != null).Aggregate(TimeSpan.Zero, (t, f) => t + (f.SalidaUtc!.Value - f.EntradaUtc)));
            }
        }
    }

    [Fact]
    public async Task Un_Gestor_CAE_sin_Asignacion_de_Cartera_sobre_un_Cliente_empresarial_no_lo_ve_en_el_informe()
    {
        Ingreso(_contratoA, _ana, A(Lunes, 8), A(Lunes, 9));
        Ingreso(_contratoB, _luis, A(Lunes, 8), A(Lunes, 10), "Luis Gil");

        var conCarteraA = await Handler(new AlcanceDatosServiceFalso(
                tieneAccesoTotal: false, clienteIdsVisibles: [_clienteA.Id], empresaIdsVisibles: []))
            .Handle(new(Lunes, Domingo), CancellationToken.None);
        var sinCartera = await Handler(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: []))
            .Handle(new(Lunes, Domingo), CancellationToken.None);
        var todoElTenant = await Handler().Handle(new(Lunes, Domingo), CancellationToken.None);

        conCarteraA.PorTrabajador.Select(t => t.Nombre).Should().Equal("Ana Pérez");
        conCarteraA.PorCentro.Select(c => c.Id).Should().Equal(_centroA.Id);
        conCarteraA.PorEmpresaContratista.Single().Permanencia.Should().Be(TimeSpan.FromHours(1), "las horas del Cliente empresarial B no suman");
        conCarteraA.PorEmpresaContratista.Single().Nombre.Should().BeNull("el contrato es visible pero la Empresa queda fuera del ámbito de lectura");

        sinCartera.PorTrabajador.Should().BeEmpty();
        sinCartera.PorCentro.Should().BeEmpty();
        sinCartera.PorEmpresaContratista.Should().BeEmpty();
        todoElTenant.PorTrabajador.Should().HaveCount(2);
    }

    [Fact]
    public async Task Sin_LeerInbound_el_informe_sale_vacio()
    {
        Ingreso(_contratoA, _ana, A(Lunes, 8), A(Lunes, 9));

        var informe = await new ObtenerInformePermanenciaQueryHandler(
                Bitacora(), _contratos, _centros, _empresas, new AlcanceDatosServiceFalso(),
                new AutorizacionInboundSoloCon(CapacidadInbound.ControlarAcceso), new UsuarioLecturaInboundFalso())
            .Handle(new(Lunes, Domingo), CancellationToken.None);
        var largo = await new ObtenerInformePermanenciaQueryHandler(
                Bitacora(), _contratos, _centros, _empresas, new AlcanceDatosServiceFalso(),
                new AutorizacionInboundSoloCon(CapacidadInbound.ControlarAcceso), new UsuarioLecturaInboundFalso())
            .Handle(new(Domingo.AddDays(-1000), Domingo), CancellationToken.None);

        (informe.Desde, informe.Hasta, informe.DiasLaborables).Should().Be((Lunes, Domingo, 0));
        largo.Desde.Should().Be(Domingo.AddDays(-365), "el rango efectivo es el mismo con o sin capacidad");
        informe.PorTrabajador.Should().BeEmpty();
        informe.PorEmpresaContratista.Should().BeEmpty();
        informe.PorCentro.Should().BeEmpty();
    }

    [Fact]
    public async Task Cada_fila_dice_cuantos_Centros_visita_y_cuantos_Trabajadores_distintos_suma()
    {
        // Ana: dos Centros (A y B); Luis: solo A. La Empresa contratista de Ana y Luis en A son distintas; en B, Ana es de Montajes.
        Ingreso(_contratoA, _ana, A(Lunes, 8), A(Lunes, 12));
        Ingreso(_contratoB, _ana, A(Lunes.AddDays(1), 8), A(Lunes.AddDays(1), 12));
        Ingreso(_contratoA, _luis, A(Lunes, 8), A(Lunes, 12), "Luis Gil");
        Ingreso(_contratoAOtra, _luis, A(Lunes.AddDays(2), 8), A(Lunes.AddDays(2), 12), "Luis Gil");

        var informe = await Handler().Handle(new(Lunes, Domingo), CancellationToken.None);

        var ana = informe.PorTrabajador.Single(t => t.Nombre == "Ana Pérez");
        (ana.CentrosVisitados, ana.Trabajadores).Should().Be((2, 1));
        var luis = informe.PorTrabajador.Single(t => t.Nombre == "Luis Gil");
        (luis.CentrosVisitados, luis.Trabajadores).Should().Be((1, 1));
        var montajes = informe.PorEmpresaContratista.Single(e => e.Id == _contratista.Id);
        (montajes.CentrosVisitados, montajes.Trabajadores).Should().Be((2, 2), "Ana y Luis, en los Centros A y B");
        var otra = informe.PorEmpresaContratista.Single(e => e.Id == _otraContratista.Id);
        (otra.CentrosVisitados, otra.Trabajadores).Should().Be((1, 1));
        var centroA = informe.PorCentro.Single(c => c.Id == _centroA.Id);
        (centroA.CentrosVisitados, centroA.Trabajadores).Should().Be((1, 2), "un Centro es un solo Centro; Ana y Luis lo pisaron");
        informe.PorCentro.Single(c => c.Id == _centroB.Id).Trabajadores.Should().Be(1);
    }

    [Fact]
    public async Task Los_ingresos_sin_salida_cuentan_Centros_y_Trabajadores_pero_no_dias_ni_horas()
    {
        Ingreso(_contratoA, _ana, A(Lunes, 8), A(Lunes, 12));
        Ingreso(_contratoB, _ana, A(Lunes.AddDays(1), 8), null);
        Ingreso(_contratoB, _luis, A(Lunes, 9), null, "Luis Gil");

        var informe = await Handler().Handle(new(Lunes, Domingo), CancellationToken.None);

        var ana = informe.PorTrabajador.Single(t => t.Nombre == "Ana Pérez");
        (ana.Dias, ana.CentrosVisitados).Should().Be((1, 2), "el martes sin salida no suma día, pero Ana estuvo en el Centro B");
        var luis = informe.PorTrabajador.Single(t => t.Nombre == "Luis Gil");
        (luis.Dias, luis.CentrosVisitados, luis.MediaPorJornada).Should().Be((0, 1, (TimeSpan?)null));
        var centroB = informe.PorCentro.Single(c => c.Id == _centroB.Id);
        (centroB.Dias, centroB.Trabajadores, centroB.Permanencia).Should().Be((0, 2, TimeSpan.Zero));
    }

    [Fact]
    public async Task La_media_por_jornada_solo_existe_por_Trabajador_y_es_su_permanencia_entre_sus_dias()
    {
        // Ana: dos jornadas (4 h y 2 h + 2 h el mismo día en dos Centros) = 8 h en 2 días = 4 h por jornada.
        Ingreso(_contratoA, _ana, A(Lunes, 8), A(Lunes, 12));
        Ingreso(_contratoA, _ana, A(Lunes.AddDays(1), 8), A(Lunes.AddDays(1), 10));
        Ingreso(_contratoB, _ana, A(Lunes.AddDays(1), 14), A(Lunes.AddDays(1), 16));
        Ingreso(_contratoA, _luis, A(Lunes, 8), A(Lunes, 16), "Luis Gil");

        var informe = await Handler().Handle(new(Lunes, Domingo), CancellationToken.None);

        informe.PorTrabajador.Single(t => t.Nombre == "Ana Pérez").MediaPorJornada.Should().Be(TimeSpan.FromHours(4));
        informe.PorTrabajador.Single(t => t.Nombre == "Luis Gil").MediaPorJornada.Should().Be(TimeSpan.FromHours(8));
        informe.PorEmpresaContratista.Should().OnlyContain(e => e.MediaPorJornada == null,
            "en una Empresa contratista el cociente sumaría las horas de varios Trabajadores el mismo día (decisión del módulo, 2026-11-23)");
        informe.PorCentro.Should().OnlyContain(c => c.MediaPorJornada == null);
        ObtenerInformePermanenciaQueryHandler.CalcularMediaPorJornada(TimeSpan.FromHours(5), 0).Should().BeNull();
    }

    [Fact]
    public async Task Dos_Trabajadores_con_el_mismo_nombre_tienen_cada_uno_su_media_y_no_se_mezclan()
    {
        Ingreso(_contratoA, Guid.NewGuid(), A(Lunes, 8), A(Lunes, 10));
        Ingreso(_contratoA, Guid.NewGuid(), A(Lunes, 8), A(Lunes, 14));

        var informe = await Handler().Handle(new(Lunes, Domingo), CancellationToken.None);

        informe.PorTrabajador.Select(t => t.MediaPorJornada).Should().BeEquivalentTo(
            new TimeSpan?[] { TimeSpan.FromHours(2), TimeSpan.FromHours(6) });
        informe.PorEmpresaContratista.Single().Trabajadores.Should().Be(2);
    }

    [Fact]
    public async Task Los_totales_cuentan_los_distintos_de_cada_eje_y_no_la_suma_de_las_filas()
    {
        Ingreso(_contratoA, _ana, A(Lunes, 8), A(Lunes, 12));
        Ingreso(_contratoB, _ana, A(Lunes.AddDays(1), 8), A(Lunes.AddDays(1), 9));
        Ingreso(_contratoAOtra, _luis, A(Lunes, 8), null, "Luis Gil");

        var informe = await Handler().Handle(new(Lunes, Domingo), CancellationToken.None);

        informe.Totales.Should().Be(new TotalesPermanenciaDto(
            Trabajadores: 2, EmpresasContratistas: 2, Centros: 2, Ingresos: 2, IngresosSinSalida: 1, Permanencia: TimeSpan.FromHours(5)));
        informe.PorCentro.Sum(c => c.Trabajadores).Should().Be(3, "Ana cuenta en cada Centro, y en los totales una sola vez");
    }

    [Fact]
    public async Task El_mismo_Id_de_Trabajador_en_dos_Tenants_TEC_son_dos_Trabajadores_en_la_fila_y_en_los_totales()
    {
        var mismoIdDeOrigen = Guid.NewGuid();
        Ingreso(_contratoA, mismoIdDeOrigen, A(Lunes, 8), A(Lunes, 10));
        Ingreso(_contratoA, mismoIdDeOrigen, A(Lunes, 8), A(Lunes, 10), tenantTec: Guid.NewGuid());

        var informe = await Handler().Handle(new(Lunes, Domingo), CancellationToken.None);

        informe.PorEmpresaContratista.Single().Trabajadores.Should().Be(2);
        informe.Totales.Trabajadores.Should().Be(2);
    }

    [Fact]
    public async Task Los_totales_respetan_la_Asignacion_de_Cartera_y_salen_a_cero_sin_LeerInbound()
    {
        Ingreso(_contratoA, _ana, A(Lunes, 8), A(Lunes, 9));
        Ingreso(_contratoB, _luis, A(Lunes, 8), A(Lunes, 10), "Luis Gil");

        var conCarteraA = await Handler(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteA.Id]))
            .Handle(new(Lunes, Domingo), CancellationToken.None);
        var sinCartera = await Handler(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: []))
            .Handle(new(Lunes, Domingo), CancellationToken.None);
        var sinCapacidad = await new ObtenerInformePermanenciaQueryHandler(
                Bitacora(), _contratos, _centros, _empresas, new AlcanceDatosServiceFalso(),
                new AutorizacionInboundSoloCon(CapacidadInbound.ControlarAcceso), new UsuarioLecturaInboundFalso())
            .Handle(new(Lunes, Domingo), CancellationToken.None);

        conCarteraA.Totales.Should().Be(new TotalesPermanenciaDto(1, 1, 1, 1, 0, TimeSpan.FromHours(1)), "solo el Cliente empresarial A");
        sinCartera.Totales.Should().Be(TotalesPermanenciaDto.Cero);
        sinCapacidad.Totales.Should().Be(TotalesPermanenciaDto.Cero);
    }

    [Fact]
    public async Task Tres_lotes_conservan_los_tres_resumenes_los_distintos_y_el_ultimo_nombre()
    {
        Ingreso(_contratoA, _ana, A(Lunes, 8), A(Lunes, 10));
        Ingreso(_contratoB, _ana, A(Lunes.AddDays(1), 8), A(Lunes.AddDays(1), 12));
        Ingreso(_contratoA, _luis, A(Lunes, 9), A(Lunes, 10), "Luis");
        const int abiertas = 1100;
        for (var i = 0; i < abiertas; i++)
            Ingreso(_contratoB, _ana, A(Lunes.AddDays(2), 8).AddSeconds(i), null, $"Ana {i}");

        var informe = await Handler().Handle(new(Lunes, Domingo), default);

        informe.Totales.Should().Be(new TotalesPermanenciaDto(2, 1, 2, 3, abiertas, TimeSpan.FromHours(7)));
        informe.PorTrabajador.Should().Equal(
            new ResumenPermanenciaDto(null, "Ana 1099", 2, 0.4m, TimeSpan.FromHours(6), 2, abiertas)
            { CentrosVisitados = 2, Trabajadores = 1, MediaPorJornada = TimeSpan.FromHours(3) },
            new ResumenPermanenciaDto(null, "Luis", 1, 0.2m, TimeSpan.FromHours(1), 1, 0)
            { CentrosVisitados = 1, Trabajadores = 1, MediaPorJornada = TimeSpan.FromHours(1) });
        informe.PorEmpresaContratista.Should().Equal(
            new ResumenPermanenciaDto(_contratista.Id, _contratista.RazonSocial, 2, 0.4m, TimeSpan.FromHours(7), 3, abiertas)
            { CentrosVisitados = 2, Trabajadores = 2 });
        informe.PorCentro.Should().Equal(
            new ResumenPermanenciaDto(_centroA.Id, _centroA.Nombre, 1, 0.2m, TimeSpan.FromHours(3), 2, 0)
            { CentrosVisitados = 1, Trabajadores = 2 },
            new ResumenPermanenciaDto(_centroB.Id, _centroB.Nombre, 1, 0.2m, TimeSpan.FromHours(4), 1, abiertas)
            { CentrosVisitados = 1, Trabajadores = 1 });
    }

    [Fact]
    public async Task El_desempate_del_cursor_no_cambia_el_primer_nombre_de_la_entrada_mas_reciente()
    {
        Ingreso(_contratoA, _ana, A(Lunes, 8), null, "Ana Pérez");
        Ingreso(_contratoB, _ana, A(Lunes, 8), null, "Ana García");
        _registros.Sort((a, b) => a.Id.CompareTo(b.Id));

        var informe = await Handler().Handle(new(Lunes, Domingo), default);

        // Mutación: elegir el nombre por Id descendente en vez del primero que encontraba MaxBy.
        informe.PorTrabajador.Single().Nombre.Should().Be(_registros[0].SujetoNombre);
    }

    [Fact]
    public async Task Un_reintento_descarta_los_acumuladores_y_lee_todos_los_lotes_en_una_instantanea()
    {
        Ingreso(_contratoA, _ana, A(Lunes, 8), A(Lunes, 10));
        var cartera = new CarteraPorIntento(_clienteA.Id, _clienteB.Id);
        _contratos.EntreIntentos = () => Ingreso(_contratoB, _luis, A(Lunes, 11), null, "Luis");

        var informe = await Handler(cartera).Handle(new(Lunes, Domingo), default);

        // Mutaciones: leer sin instantánea o conservar la cartera o las sumas del primer intento.
        _contratos.InstantaneasAbiertas.Should().Be(1);
        _contratos.LecturasFueraDeInstantanea.Should().Be(0);
        cartera.Intentos.Should().Be(2);
        informe.PorCentro.Single().Id.Should().Be(_centroB.Id);
        informe.Totales.Should().Be(new TotalesPermanenciaDto(1, 1, 1, 0, 1, TimeSpan.Zero));
    }

    private sealed class CarteraPorIntento(Guid primero, Guid segundo)
        : AlcanceDatosServiceFalso(tieneAccesoTotal: false), IAlcanceDatosService, IInvalidadorAlcance
    {
        public int Intentos { get; private set; }

        public void Invalidar() => Intentos++;

        Task<IReadOnlyList<Guid>?> IAlcanceDatosService.ObtenerClienteIdsVisiblesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Guid>?>([Intentos == 1 ? primero : segundo]);
    }

    private ObtenerInformePermanenciaQueryHandler Handler(AlcanceDatosServiceFalso? alcance = null) =>
        new(Bitacora(), _contratos, _centros, _empresas, alcance ?? new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), new UsuarioLecturaInboundFalso());

    private BitacoraAccesoQueryContextFalso Bitacora() => new(_registros);

    private static DateTime A(DateOnly dia, int hora, int minuto = 0) =>
        DiaDeNegocio.InicioEnUtc(dia).AddHours(hora).AddMinutes(minuto);

    /// <summary>Una entrada y, si se da, su salida (AF-06b): del mismo Trabajador y Tenant TEC.</summary>
    private RegistroAcceso Ingreso(
        ContratoAcceso contrato, Guid trabajador, DateTime entradaUtc, DateTime? salidaUtc, string nombre = "Ana Pérez",
        Guid? tenantTec = null)
    {
        var lugar = new RegistroAcceso.LugarRegistroAcceso(contrato.CentroId, contrato.Id, contrato.EmpresaContratistaId);
        var entrada = RegistroAcceso.Registrar(
            TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb, lugar,
            new RegistroAcceso.Sujeto(Guid.NewGuid(), tenantTec ?? _tenantTec, trabajador, nombre),
            VeredictoRegistroAcceso.Autorizado, entradaUtc, entradaUtc, Guid.NewGuid(), null, Guid.NewGuid());
        _registros.Add(entrada);
        if (salidaUtc is { } salida)
            _registros.Add(RegistroAcceso.RegistrarSalida(
                entrada, MedioRegistroAcceso.PorteriaWeb,
                new RegistroAcceso.Sujeto(entrada.CredencialId, entrada.TenantOrigenId, entrada.TrabajadorOrigenId, entrada.SujetoNombre),
                VeredictoRegistroAcceso.Autorizado, salida, salida, Guid.NewGuid(), null, Guid.NewGuid()));
        return entrada;
    }

    private sealed class BitacoraAccesoQueryContextFalso(List<RegistroAcceso> lista, Dictionary<Guid, string?>? documentos = null) : IBitacoraAccesoQueryContext
    {
        public IQueryable<RegistroAcceso> RegistrosAcceso => new TestAsyncQueryable<RegistroAcceso>(lista.AsQueryable(), unaLectura: true);
        public IQueryable<Guid> EntradasConCredencialEmitida(Guid centroId) => throw new NotSupportedException();
        public List<Guid> DocumentosPedidos { get; } = [];
        public IQueryable<DocumentoDeCredencial> DocumentosDeCredencial(IReadOnlyCollection<Guid> credencialIds)
        {
            DocumentosPedidos.AddRange(credencialIds);
            return new TestAsyncQueryable<DocumentoDeCredencial>(credencialIds
                .Select(id => new DocumentoDeCredencial(id, documentos?.GetValueOrDefault(id))).AsQueryable());
        }
    }

    private sealed class AutorizacionInboundSoloCon(CapacidadInbound concedida) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(capacidad == concedida);
    }
}
