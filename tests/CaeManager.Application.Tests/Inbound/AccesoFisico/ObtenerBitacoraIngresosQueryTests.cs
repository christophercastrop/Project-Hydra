using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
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
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

/// <summary>
/// Bitácora de ingresos del Tenant TCE (AF-08a): emparejado de entrada y salida, «Sin salida», alcance de la Asignación de
/// Cartera por el Cliente empresarial del contrato de acceso de la entrada, <c>LeerInbound</c>, filtros y paginación. La
/// traducción a SQL de las subconsultas la prueba <c>BitacoraIngresosBajoRuntimeTests</c>; aquí, la regla.
/// </summary>
public class ObtenerBitacoraIngresosQueryTests
{
    private static readonly DateOnly Dia = new(2026, 11, 10);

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

    private readonly BitacoraAccesoQueryContextFalso _bitacora = new();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly EmpresasQueryContextFalso _empresas = new();

    public ObtenerBitacoraIngresosQueryTests()
    {
        _centroA = new Centro(_clienteA.Id, _clienteA.Id, "Nave logística norte");
        _centroB = new Centro(_clienteB.Id, _clienteB.Id, "Planta sur");
        _contratoA = ContratoAcceso.Crear(_clienteA.Id, _centroA.Id, _contratista.Id, Dia.AddDays(-30), null, null);
        _contratoAOtra = ContratoAcceso.Crear(_clienteA.Id, _centroA.Id, _otraContratista.Id, Dia.AddDays(-30), null, null);
        _contratoB = ContratoAcceso.Crear(_clienteB.Id, _centroB.Id, _contratista.Id, Dia.AddDays(-30), null, null);
        _contratos.ListaContratos.AddRange([_contratoA, _contratoAOtra, _contratoB]);
        _centros.ListaCentros.AddRange([_centroA, _centroB]);
        _empresas.ListaEmpresas.AddRange([_clienteA, _clienteB, _contratista, _otraContratista]);
    }

    [Fact]
    public async Task Empareja_cada_entrada_con_su_primera_salida_y_marca_sin_salida_la_que_no_la_tiene()
    {
        var entrada = Entrar(_contratoA, _ana, A(Dia, 8));
        // Dos salidas sobre la misma entrada abierta (dos dispositivos que la cierran): cuenta la primera en el tiempo, no la
        // primera guardada.
        Salir(entrada, A(Dia, 17));
        Salir(entrada, A(Dia, 16, 5));
        var abierta = Entrar(_contratoA, _ana, A(Dia.AddDays(1), 8));

        var bitacora = await Handler().Handle(new ObtenerBitacoraIngresosQuery(), CancellationToken.None);

        bitacora.Ingresos.TotalElementos.Should().Be(2, "una fila por entrada; las salidas no tienen fila propia");
        bitacora.Ingresos.Elementos.Select(i => (i.EntradaId, i.SalidaUtc)).Should().Equal(
            (abierta.Id, (DateTime?)null), (entrada.Id, A(Dia, 16, 5)));
        bitacora.EntradasSinSalida.Should().Be(1);
        var cerrada = bitacora.Ingresos.Elementos[1];
        cerrada.Trabajador.Should().Be("Ana Pérez");
        cerrada.Centro.Should().Be("Nave logística norte");
        cerrada.EmpresaContratista.Should().Be("Montajes Moncayo S.L.");
        cerrada.CentroId.Should().Be(_centroA.Id);
        cerrada.EmpresaContratistaId.Should().Be(_contratista.Id);
    }

    [Fact]
    public async Task Una_segunda_entrada_antes_de_la_salida_deja_sin_salida_a_la_primera()
    {
        var primera = Entrar(_contratoA, _ana, A(Dia, 8));
        var segunda = Entrar(_contratoA, _ana, A(Dia, 10));
        Salir(segunda, A(Dia, 12));

        var bitacora = await Handler().Handle(new ObtenerBitacoraIngresosQuery(), CancellationToken.None);

        bitacora.Ingresos.Elementos.Select(i => (i.EntradaId, i.SalidaUtc)).Should().Equal(
            (segunda.Id, (DateTime?)A(Dia, 12)), (primera.Id, (DateTime?)null));
        bitacora.EntradasSinSalida.Should().Be(1);
    }

    [Fact]
    public async Task La_salida_de_otro_Trabajador_de_otro_Centro_o_anterior_a_la_entrada_no_la_cierra()
    {
        // Cada salida cierra su propia entrada, como exige el dominio; ninguna cierra la entrada observada de Ana en el Centro A:
        // la de una visita anterior de Ana al mismo Centro, la de otro Trabajador en el mismo Centro y la de Ana en otro Centro.
        // Las entradas ajenas van antes de la observada: entre ella y la salida ajena no queda ninguna entrada intermedia que
        // tape la falta de la condición de Centro o de Trabajador.
        var anterior = Entrar(_contratoA, _ana, A(Dia, 6));
        Salir(anterior, A(Dia, 7));
        var deLuis = Entrar(_contratoA, _luis, A(Dia, 7, 30), "Luis Gil");
        var enOtroCentro = Entrar(_contratoB, _ana, A(Dia, 7, 45));
        var entrada = Entrar(_contratoA, _ana, A(Dia, 8));
        Salir(deLuis, A(Dia, 9));
        Salir(enOtroCentro, A(Dia, 10));

        var bitacora = await Handler().Handle(new ObtenerBitacoraIngresosQuery(), CancellationToken.None);

        bitacora.Ingresos.Elementos.Select(i => (i.EntradaId, i.SalidaUtc)).Should().Equal(
            (entrada.Id, (DateTime?)null), (enOtroCentro.Id, (DateTime?)A(Dia, 10)), (deLuis.Id, (DateTime?)A(Dia, 9)),
            (anterior.Id, (DateTime?)A(Dia, 7)));
        bitacora.EntradasSinSalida.Should().Be(1);
    }

    [Fact]
    public async Task El_mismo_Trabajador_de_otro_Tenant_TEC_no_cierra_la_entrada()
    {
        // El mismo identificador de Trabajador en otro Tenant TEC entra en el mismo Centro antes y sale después: su entrada no
        // queda entre la observada y su salida, así que no tapa la falta de la condición de Tenant TEC.
        var deOtroTenantTec = Entrar(_contratoA, _ana, A(Dia, 7, 30), tenantTec: Guid.NewGuid());
        var entrada = Entrar(_contratoA, _ana, A(Dia, 8));
        Salir(deOtroTenantTec, A(Dia, 9));

        var bitacora = await Handler().Handle(new ObtenerBitacoraIngresosQuery(), CancellationToken.None);

        bitacora.Ingresos.Elementos.Select(i => (i.EntradaId, i.SalidaUtc)).Should().Equal(
            (entrada.Id, (DateTime?)null), (deOtroTenantTec.Id, (DateTime?)A(Dia, 9)));
    }

    [Fact]
    public async Task Un_Gestor_CAE_sin_Asignacion_de_Cartera_sobre_un_Cliente_empresarial_no_ve_sus_registros()
    {
        var deA = Entrar(_contratoA, _ana, A(Dia, 8));
        var deB = Entrar(_contratoB, _luis, A(Dia, 9), "Luis Gil");
        Salir(deB, A(Dia, 15));

        var conCarteraA = await Handler(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteA.Id]))
            .Handle(new ObtenerBitacoraIngresosQuery(), CancellationToken.None);
        var sinCartera = await Handler(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: []))
            .Handle(new ObtenerBitacoraIngresosQuery(), CancellationToken.None);
        var todoElTenant = await Handler().Handle(new ObtenerBitacoraIngresosQuery(), CancellationToken.None);

        conCarteraA.Ingresos.Elementos.Select(i => i.EntradaId).Should().Equal([deA.Id], "el Cliente empresarial B no está en su cartera");
        conCarteraA.Ingresos.TotalElementos.Should().Be(1);
        conCarteraA.EntradasSinSalida.Should().Be(1);
        sinCartera.Ingresos.TotalElementos.Should().Be(0, "una cartera vacía no ve nada");
        sinCartera.EntradasSinSalida.Should().Be(0);
        todoElTenant.Ingresos.Elementos.Select(i => i.EntradaId).Should().BeEquivalentTo([deA.Id, deB.Id]);
    }

    [Fact]
    public async Task Un_contrato_eliminado_oculta_sus_registros_a_quien_filtra_por_cartera_y_no_a_quien_ve_todo_el_Tenant()
    {
        var entrada = Entrar(_contratoA, _ana, A(Dia, 8));
        // El dominio solo elimina un contrato Cancelado o que no ha empezado: la baja se da antes de su inicio.
        _contratoA.Eliminar(_contratoA.FechaInicio.AddDays(-1), Guid.NewGuid());

        var conCartera = await Handler(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteA.Id]))
            .Handle(new ObtenerBitacoraIngresosQuery(), CancellationToken.None);
        var todoElTenant = await Handler().Handle(new ObtenerBitacoraIngresosQuery(), CancellationToken.None);

        conCartera.Ingresos.TotalElementos.Should().Be(0, "atajo declarado: la cartera se resuelve por el contrato vivo");
        todoElTenant.Ingresos.Elementos.Select(i => i.EntradaId).Should().Equal([entrada.Id]);
    }

    [Fact]
    public async Task Las_opciones_incluyen_todas_las_entradas_visibles_sin_repetir_ni_usar_la_empresa_del_contrato()
    {
        var ajena = new Empresa("Montajes fuera de cartera", "B12345674");
        var segunda = new Empresa("Montajes del Sur", "B10380228");
        _empresas.ListaEmpresas.AddRange([segunda, ajena]);
        _contratoA.AnadirParticipacion(segunda.Id, Dia);
        _contratoB.AnadirParticipacion(ajena.Id, Dia);
        // El contrato visible de _otraContratista no tiene ingresos.
        Entrar(_contratoA, _ana, A(Dia, 10));
        Entrar(_contratoA, _ana, A(Dia, 9));
        Entrar(_contratoA, _luis, A(Dia, 8), empresaContratistaId: segunda.Id);
        Entrar(_contratoB, _ana, A(Dia, 7), empresaContratistaId: ajena.Id);
        var handler = Handler(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteA.Id],
            empresaIdsVisibles: [segunda.Id]));
        var consulta = new ObtenerBitacoraIngresosQuery(TamanoPagina: 1);

        var pagina = await handler.Handle(consulta, CancellationToken.None);
        var opciones = await handler.Handle(consulta with { SoloOpciones = true }, CancellationToken.None);

        var entrada = pagina.Ingresos.Elementos.Should().ContainSingle().Which;
        entrada.EmpresaContratistaId.Should().Be(_contratista.Id);
        entrada.EmpresaContratista.Should().BeNull();
        opciones.EmpresasContratistas.Should().BeEquivalentTo(new[]
        {
            new OpcionFiltroBitacoraDto(_contratista.Id, null),
            new OpcionFiltroBitacoraDto(segunda.Id, segunda.RazonSocial),
        });
        opciones.Centros.Should().ContainSingle().Which.Should().Be(new OpcionFiltroBitacoraDto(_centroA.Id, _centroA.Nombre));
        opciones.Ingresos.Elementos.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_LeerInbound_la_bitacora_sale_vacia()
    {
        Entrar(_contratoA, _ana, A(Dia, 8));

        var bitacora = await new ObtenerBitacoraIngresosQueryHandler(
                _bitacora, _contratos, _centros, _empresas, new AlcanceDatosServiceFalso(),
                new AutorizacionInboundSoloCon(CapacidadInbound.ControlarAcceso), new UsuarioLecturaInboundFalso())
            .Handle(new ObtenerBitacoraIngresosQuery(Pagina: 3, TamanoPagina: 10), CancellationToken.None);

        bitacora.Ingresos.Elementos.Should().BeEmpty();
        bitacora.Ingresos.TotalElementos.Should().Be(0);
        bitacora.EntradasSinSalida.Should().Be(0);
        bitacora.Ingresos.Pagina.Should().Be(3);
    }

    [Fact]
    public async Task Sin_LeerInbound_las_opciones_de_los_filtros_salen_vacias()
    {
        Entrar(_contratoA, _ana, A(Dia, 8));

        var opciones = await new ObtenerBitacoraIngresosQueryHandler(
                _bitacora, _contratos, _centros, _empresas, new AlcanceDatosServiceFalso(),
                new AutorizacionInboundSoloCon(CapacidadInbound.ControlarAcceso), new UsuarioLecturaInboundFalso())
            .Handle(new ObtenerBitacoraIngresosQuery { SoloOpciones = true }, CancellationToken.None);

        opciones.Centros.Should().BeEmpty("el rol de control de acceso no tiene LeerInbound");
        opciones.EmpresasContratistas.Should().BeEmpty();
    }

    [Fact]
    public async Task Los_filtros_de_Centro_Empresa_contratista_y_Trabajador_acotan_y_se_combinan()
    {
        var anaA = Entrar(_contratoA, _ana, A(Dia, 8));
        var luisAOtra = Entrar(_contratoAOtra, _luis, A(Dia, 9), "Luis Gil");
        var anaB = Entrar(_contratoB, _ana, A(Dia, 10));

        async Task<IEnumerable<Guid>> Ids(ObtenerBitacoraIngresosQuery consulta) =>
            (await Handler().Handle(consulta, CancellationToken.None)).Ingresos.Elementos.Select(i => i.EntradaId);

        (await Ids(new(CentroId: _centroA.Id))).Should().BeEquivalentTo([anaA.Id, luisAOtra.Id]);
        (await Ids(new(EmpresaContratistaId: _contratista.Id))).Should().BeEquivalentTo([anaA.Id, anaB.Id]);
        (await Ids(new(Trabajador: "  pérez "))).Should().BeEquivalentTo([anaA.Id, anaB.Id], "sin distinguir mayúsculas y sin espacios de sobra");
        (await Ids(new(CentroId: _centroA.Id, EmpresaContratistaId: _contratista.Id, Trabajador: "ANA"))).Should().Equal([anaA.Id]);
        (await Ids(new(Trabajador: "   "))).Should().HaveCount(3, "un texto en blanco no filtra");
    }

    [Fact]
    public async Task Desde_y_Hasta_son_dias_de_negocio_incluidos_en_hora_peninsular()
    {
        var antes = Entrar(_contratoA, _ana, DiaDeNegocio.InicioEnUtc(Dia).AddMinutes(-1));
        var primera = Entrar(_contratoA, _ana, DiaDeNegocio.InicioEnUtc(Dia));
        var ultima = Entrar(_contratoA, _ana, DiaDeNegocio.InicioEnUtc(Dia.AddDays(2)).AddMinutes(-1));
        var despues = Entrar(_contratoA, _ana, DiaDeNegocio.InicioEnUtc(Dia.AddDays(2)));

        var bitacora = await Handler().Handle(new ObtenerBitacoraIngresosQuery(Desde: Dia, Hasta: Dia.AddDays(1)), CancellationToken.None);

        bitacora.Ingresos.Elementos.Select(i => i.EntradaId).Should().Equal([ultima.Id, primera.Id], "el último minuto de «Hasta» cuenta");
        (await Handler().Handle(new ObtenerBitacoraIngresosQuery(Hasta: Dia.AddDays(-1)), CancellationToken.None))
            .Ingresos.Elementos.Select(i => i.EntradaId).Should().Equal([antes.Id]);
        (await Handler().Handle(new ObtenerBitacoraIngresosQuery(Desde: Dia.AddDays(2)), CancellationToken.None))
            .Ingresos.Elementos.Select(i => i.EntradaId).Should().Equal([despues.Id]);
    }

    [Fact]
    public async Task Pagina_en_orden_de_entrada_descendente_con_el_total_y_las_sin_salida_del_universo()
    {
        var entradas = Enumerable.Range(0, 7)
            .Select(h => Entrar(_contratoA, Guid.NewGuid(), A(Dia, 8 + h)))
            .ToList();
        Salir(entradas[0], A(Dia, 20));

        var segunda = await Handler().Handle(new ObtenerBitacoraIngresosQuery(Pagina: 2, TamanoPagina: 3), CancellationToken.None);
        var ultima = await Handler().Handle(new ObtenerBitacoraIngresosQuery(Pagina: 3, TamanoPagina: 3), CancellationToken.None);

        segunda.Ingresos.TotalElementos.Should().Be(7);
        segunda.EntradasSinSalida.Should().Be(6, "las sin salida cuentan todo el universo, no la página");
        segunda.Ingresos.Elementos.Select(i => i.EntradaId).Should().Equal(entradas[3].Id, entradas[2].Id, entradas[1].Id);
        ultima.Ingresos.Elementos.Select(i => i.EntradaId).Should().Equal([entradas[0].Id]);
    }

    [Fact]
    public async Task El_tamano_de_pagina_se_acota_a_500_y_la_pagina_minima_es_la_primera()
    {
        for (var i = 0; i < ObtenerBitacoraIngresosQueryHandler.TamanoPaginaMaximo + 1; i++)
            Entrar(_contratoA, Guid.NewGuid(), A(Dia, 8).AddSeconds(i));

        var bitacora = await Handler().Handle(new ObtenerBitacoraIngresosQuery(Pagina: 0, TamanoPagina: 10_000), CancellationToken.None);
        var sinRecuentos = await Handler().Handle(new ObtenerBitacoraIngresosQuery(TamanoPagina: 0, ConRecuentos: false), CancellationToken.None);

        bitacora.Ingresos.Pagina.Should().Be(1);
        bitacora.Ingresos.TamanoPagina.Should().Be(500);
        bitacora.Ingresos.Elementos.Should().HaveCount(500);
        bitacora.Ingresos.TotalElementos.Should().Be(501);
        sinRecuentos.Ingresos.Elementos.Should().ContainSingle("un tamaño de 0 se lleva a 1");
        sinRecuentos.EntradasSinSalida.Should().Be(0, "la exportación no pide el recuento");
    }

    [Fact]
    public async Task El_corte_de_registro_deja_fuera_las_entradas_y_las_salidas_guardadas_despues()
    {
        var corte = A(Dia, 12);
        var antes = Entrar(_contratoA, _ana, A(Dia, 8));
        // Una salida que el servidor guardó después del corte no cierra la entrada en la instantánea.
        Salir(antes, A(Dia, 11), registradoEnUtc: A(Dia, 13));
        // Una entrada sincronizada tarde, ocurrida antes del corte pero guardada después, no aparece.
        Entrar(_contratoA, _luis, A(Dia, 9), "Luis Gil", registradoEnUtc: A(Dia, 12, 1));
        var justo = Entrar(_contratoB, _luis, A(Dia, 10), "Luis Gil", registradoEnUtc: corte);

        var conCorte = await Handler().Handle(new ObtenerBitacoraIngresosQuery(RegistradoHastaUtc: corte), CancellationToken.None);
        var sinCorte = await Handler().Handle(new ObtenerBitacoraIngresosQuery(), CancellationToken.None);

        conCorte.Ingresos.Elementos.Select(i => (i.EntradaId, i.SalidaUtc)).Should().Equal(
            (justo.Id, (DateTime?)null), (antes.Id, (DateTime?)null));
        conCorte.Ingresos.TotalElementos.Should().Be(2);
        conCorte.EntradasSinSalida.Should().Be(2);
        sinCorte.Ingresos.TotalElementos.Should().Be(3);
        sinCorte.Ingresos.Elementos.Single(i => i.EntradaId == antes.Id).SalidaUtc.Should().Be(A(Dia, 11));
    }

    [Fact]
    public async Task Los_extremos_del_calendario_no_acotan_ni_fallan()
    {
        var entrada = Entrar(_contratoA, _ana, A(Dia, 8));

        var bitacora = await Handler().Handle(
            new ObtenerBitacoraIngresosQuery(Desde: DateOnly.MinValue, Hasta: DateOnly.MaxValue), CancellationToken.None);

        bitacora.Ingresos.Elementos.Select(i => i.EntradaId).Should().Equal([entrada.Id]);
    }

    [Fact]
    public async Task Una_pagina_enorme_no_desborda_el_desplazamiento()
    {
        Entrar(_contratoA, _ana, A(Dia, 8));

        var bitacora = await Handler().Handle(
            new ObtenerBitacoraIngresosQuery(Pagina: int.MaxValue, TamanoPagina: 500), CancellationToken.None);

        bitacora.Ingresos.Elementos.Should().BeEmpty();
        bitacora.Ingresos.TotalElementos.Should().Be(1);
        bitacora.Ingresos.Pagina.Should().Be(int.MaxValue / 500);
    }

    [Fact]
    public void Sin_las_dos_fechas_la_consulta_no_es_valida_salvo_la_de_las_opciones_de_los_filtros()
    {
        var validador = new ObtenerBitacoraIngresosQueryValidator();

        validador.Validate(new ObtenerBitacoraIngresosQuery(Desde: Dia, Hasta: Dia)).IsValid.Should().BeTrue();
        validador.Validate(new ObtenerBitacoraIngresosQuery { SoloOpciones = true }).IsValid.Should().BeTrue();
        foreach (var sinLimite in new[]
                 {
                     new ObtenerBitacoraIngresosQuery(),
                     new ObtenerBitacoraIngresosQuery(Desde: Dia),
                     new ObtenerBitacoraIngresosQuery(Hasta: Dia),
                     new ObtenerBitacoraIngresosQuery(Desde: DateOnly.MinValue, Hasta: Dia),
                     new ObtenerBitacoraIngresosQuery(Desde: Dia, Hasta: DateOnly.MaxValue),
                 })
        {
            validador.Validate(sinLimite).IsValid.Should().BeFalse($"{sinLimite.Desde} a {sinLimite.Hasta} no acota la lectura");
        }
    }

    [Fact]
    public void La_consulta_admite_366_dias_y_rechaza_uno_mas()
    {
        var validador = new ObtenerBitacoraIngresosQueryValidator();

        validador.Validate(new ObtenerBitacoraIngresosQuery(Desde: Dia.AddDays(-365), Hasta: Dia)).IsValid.Should().BeTrue();
        validador.Validate(new ObtenerBitacoraIngresosQuery(Desde: Dia.AddDays(-366), Hasta: Dia))
            .Errors.Should().ContainSingle().Which.ErrorMessage.Should().Be("El rango no puede abarcar más de 366 días.");
        validador.Validate(new ObtenerBitacoraIngresosQuery(Desde: Dia.AddDays(-366), Hasta: Dia) { SoloOpciones = true }).IsValid.Should().BeTrue();
    }

    // El listado empieza en Dia: lo anterior no está en su recuento y aquí sí, con la misma definición de «Sin salida».
    [Fact]
    public async Task Las_anteriores_son_las_que_el_listado_daria_sin_salida_en_los_366_dias_previos()
    {
        var masAntigua = Entrar(_contratoA, _luis, A(Dia.AddDays(-366), 8), "Luis Gil");
        Entrar(_contratoA, _luis, A(Dia.AddDays(-367), 8), "Luis Gil");
        var reemplazada = Entrar(_contratoA, _ana, A(Dia.AddDays(-3), 8));
        Salir(Entrar(_contratoA, _ana, A(Dia.AddDays(-2), 8)), A(Dia.AddDays(-2), 15));
        // Su salida está ya dentro del periodo: no es una entrada sin salida.
        Salir(Entrar(_contratoB, _ana, A(Dia.AddDays(-1), 20)), A(Dia, 4));
        var vispera = Entrar(_contratoB, _luis, A(Dia.AddDays(-1), 23, 59), "Luis Gil");
        Entrar(_contratoA, _ana, A(Dia, 0));
        var listado = new ObtenerBitacoraIngresosQuery(Desde: Dia, Hasta: Dia);

        var recuento = await Anteriores().Handle(new(listado), CancellationToken.None);
        var conEntradas = await Anteriores().Handle(new(listado, ConEntradas: true), CancellationToken.None);
        var previo = await Handler().Handle(
            new ObtenerBitacoraIngresosQuery(Desde: Dia.AddDays(-366), Hasta: Dia.AddDays(-1)), CancellationToken.None);

        recuento.Total.Should().Be(3);
        recuento.Entradas.Should().BeEmpty("solo se pidió el recuento");
        conEntradas.Total.Should().Be(3);
        conEntradas.Entradas.Select(e => e.EntradaId).Should().Equal([vispera.Id, reemplazada.Id, masAntigua.Id], "la más reciente primero");
        previo.EntradasSinSalida.Should().Be(recuento.Total);
        conEntradas.Entradas.Should().Equal(previo.Ingresos.Elementos.Where(i => i.SalidaUtc is null));
    }

    [Fact]
    public async Task Las_anteriores_respetan_la_cartera_y_los_filtros_del_listado()
    {
        var deA = Entrar(_contratoA, _ana, A(Dia.AddDays(-2), 8));
        var deAOtra = Entrar(_contratoAOtra, _luis, A(Dia.AddDays(-2), 9), "Luis Gil");
        var deB = Entrar(_contratoB, _luis, A(Dia.AddDays(-2), 10), "Luis Gil");
        var listado = new ObtenerBitacoraIngresosQuery(Desde: Dia, Hasta: Dia);

        async Task<IEnumerable<Guid>> Ids(ObtenerBitacoraIngresosQuery consulta, params Guid[]? cartera)
        {
            var alcance = cartera is null ? null : new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: cartera);
            var anteriores = await Anteriores(alcance).Handle(new(consulta, ConEntradas: true), CancellationToken.None);
            anteriores.Total.Should().Be(anteriores.Entradas.Count);
            return anteriores.Entradas.Select(e => e.EntradaId);
        }

        (await Ids(listado, null)).Should().BeEquivalentTo([deA.Id, deAOtra.Id, deB.Id], "control");
        (await Ids(listado, _clienteA.Id)).Should().BeEquivalentTo([deA.Id, deAOtra.Id]);
        (await Ids(listado, [])).Should().BeEmpty("una cartera vacía no ve nada");
        (await Ids(listado with { CentroId = _centroB.Id }, null)).Should().Equal([deB.Id]);
        (await Ids(listado with { CentroId = _centroB.Id }, _clienteA.Id)).Should().BeEmpty("el filtro no amplía la cartera");
        (await Ids(listado with { EmpresaContratistaId = _otraContratista.Id }, null)).Should().Equal([deAOtra.Id]);
        (await Ids(listado with { Trabajador = "luis" }, null)).Should().BeEquivalentTo([deAOtra.Id, deB.Id]);
        // La página y las opciones del listado no cambian lo que se cuenta.
        (await Ids(listado with { Pagina = 9, TamanoPagina = 1, SoloOpciones = true }, null)).Should().HaveCount(3);
    }

    [Fact]
    public async Task Las_anteriores_traen_como_mucho_50_filas_y_el_recuento_entero()
    {
        for (var i = 0; i < 53; i++)
            Entrar(_contratoA, Guid.NewGuid(), A(Dia.AddDays(-1), 8).AddMinutes(i));

        var anteriores = await Anteriores().Handle(
            new(new ObtenerBitacoraIngresosQuery(Desde: Dia, Hasta: Dia), ConEntradas: true), CancellationToken.None);

        anteriores.Total.Should().Be(53);
        anteriores.Entradas.Should().HaveCount(50);
        anteriores.Entradas[0].EntradaUtc.Should().Be(A(Dia.AddDays(-1), 8).AddMinutes(52), "se quedan las más recientes");
    }

    [Fact]
    public async Task Las_anteriores_piden_LeerInbound_y_las_dos_fechas_del_listado()
    {
        Entrar(_contratoA, _ana, A(Dia.AddDays(-2), 8));
        var listado = new ObtenerBitacoraIngresosQuery(Desde: Dia, Hasta: Dia);
        var validador = new ObtenerEntradasSinSalidaAnterioresQueryValidator();

        (await Anteriores(puerta: new AutorizacionInboundSoloCon(CapacidadInbound.ControlarAcceso))
            .Handle(new(listado, ConEntradas: true), CancellationToken.None)).Should().Be(EntradasSinSalidaAnterioresDto.Vacio);
        validador.Validate(new ObtenerEntradasSinSalidaAnterioresQuery(listado)).IsValid.Should().BeTrue();
        validador.Validate(new ObtenerEntradasSinSalidaAnterioresQuery(listado with { Desde = null })).IsValid.Should().BeFalse();
        validador.Validate(new ObtenerEntradasSinSalidaAnterioresQuery(listado with { Desde = DateOnly.MinValue })).IsValid.Should().BeFalse();
        // Una fecha casi al principio del calendario no desborda al restar los días.
        (await Anteriores().Handle(new(listado with { Desde = new DateOnly(1, 1, 3) }), CancellationToken.None)).Total.Should().Be(0);
    }

    private ObtenerEntradasSinSalidaAnterioresQueryHandler Anteriores(
        AlcanceDatosServiceFalso? alcance = null, IAutorizacionInbound? puerta = null) =>
        new(_bitacora, _contratos, _centros, _empresas, alcance ?? new AlcanceDatosServiceFalso(),
            puerta ?? new AutorizacionInboundQuePermite(), new UsuarioLecturaInboundFalso());

    /// <summary>
    /// Con el registro de <c>AddApplication</c>: MediatR, el validador y el behavior que lo ejecuta. Los demás behaviors piden
    /// Infrastructure y no entran.
    /// </summary>
    [Fact]
    public async Task Por_MediatR_una_consulta_sin_las_dos_fechas_se_rechaza_antes_de_llegar_al_handler()
    {
        IServiceCollection servicios = new ServiceCollection();
        foreach (var registro in new ServiceCollection().AddApplication().Where(d =>
                     d.ServiceType != typeof(IPipelineBehavior<,>) || d.ImplementationType == typeof(ValidationBehavior<,>)))
            servicios.Add(registro);
        var handler = new HandlerQueAnota();
        servicios.RemoveAll<IRequestHandler<ObtenerBitacoraIngresosQuery, BitacoraIngresosDto>>();
        servicios.AddSingleton<IRequestHandler<ObtenerBitacoraIngresosQuery, BitacoraIngresosDto>>(handler);
        servicios.AddLogging();
        await using var proveedor = servicios.BuildServiceProvider();
        await using var ambito = proveedor.CreateAsyncScope();
        var mediador = ambito.ServiceProvider.GetRequiredService<IMediator>();

        var sinFechas = () => mediador.Send(new ObtenerBitacoraIngresosQuery());

        (await sinFechas.Should().ThrowAsync<FluentValidation.ValidationException>())
            .Which.Errors.Should().ContainSingle().Which.ErrorMessage.Should().Be("Indica las fechas Desde y Hasta.");
        handler.Recibidas.Should().BeEmpty();
        var acotada = new ObtenerBitacoraIngresosQuery(Desde: Dia, Hasta: Dia);
        await mediador.Send(acotada);
        handler.Recibidas.Should().Equal(acotada);
    }

    private sealed class HandlerQueAnota : IRequestHandler<ObtenerBitacoraIngresosQuery, BitacoraIngresosDto>
    {
        public List<ObtenerBitacoraIngresosQuery> Recibidas { get; } = [];

        public Task<BitacoraIngresosDto> Handle(ObtenerBitacoraIngresosQuery request, CancellationToken cancellationToken)
        {
            Recibidas.Add(request);
            return Task.FromResult(new BitacoraIngresosDto(new ResultadoPaginado<IngresoBitacoraDto>([], 0, 1, 25), 0));
        }
    }

    private ObtenerBitacoraIngresosQueryHandler Handler(AlcanceDatosServiceFalso? alcance = null) =>
        new(_bitacora, _contratos, _centros, _empresas, alcance ?? new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), new UsuarioLecturaInboundFalso());

    private static DateTime A(DateOnly dia, int hora, int minuto = 0) =>
        DiaDeNegocio.InicioEnUtc(dia).AddHours(hora).AddMinutes(minuto);

    private RegistroAcceso Entrar(
        ContratoAcceso contrato, Guid trabajador, DateTime ocurridoEnUtc, string nombre = "Ana Pérez",
        DateTime? registradoEnUtc = null, Guid? tenantTec = null, Guid? empresaContratistaId = null)
    {
        var registro = RegistroAcceso.Registrar(
            TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb,
            new RegistroAcceso.LugarRegistroAcceso(contrato.CentroId, contrato.Id, empresaContratistaId ?? contrato.EmpresaContratistaId),
            new RegistroAcceso.Sujeto(Guid.NewGuid(), tenantTec ?? _tenantTec, trabajador, nombre),
            VeredictoRegistroAcceso.Autorizado, ocurridoEnUtc, registradoEnUtc ?? ocurridoEnUtc, Guid.NewGuid(), null, Guid.NewGuid());
        _bitacora.Lista.Add(registro);
        return registro;
    }

    /// <summary>La salida sobre la entrada abierta que la abre, del mismo Trabajador y Tenant TEC (AF-06b).</summary>
    private RegistroAcceso Salir(RegistroAcceso entrada, DateTime ocurridoEnUtc, DateTime? registradoEnUtc = null)
    {
        var registro = RegistroAcceso.RegistrarSalida(
            entrada, MedioRegistroAcceso.PorteriaWeb,
            new RegistroAcceso.Sujeto(entrada.CredencialId, entrada.TenantOrigenId, entrada.TrabajadorOrigenId, entrada.SujetoNombre),
            VeredictoRegistroAcceso.Autorizado, ocurridoEnUtc, registradoEnUtc ?? ocurridoEnUtc, Guid.NewGuid(), null, Guid.NewGuid());
        _bitacora.Lista.Add(registro);
        return registro;
    }

    private sealed class BitacoraAccesoQueryContextFalso : IBitacoraAccesoQueryContext
    {
        public List<RegistroAcceso> Lista { get; } = [];
        public IQueryable<RegistroAcceso> RegistrosAcceso => new TestAsyncQueryable<RegistroAcceso>(Lista.AsQueryable());
        public IQueryable<Guid> EntradasConCredencialEmitida(Guid centroId) => throw new NotSupportedException();
    }

    private sealed class AutorizacionInboundSoloCon(CapacidadInbound concedida) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(capacidad == concedida);
    }
}
