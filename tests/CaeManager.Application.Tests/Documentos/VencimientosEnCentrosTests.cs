using CaeManager.Application.Documentos;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>
/// Los avisos usan la misma fecha que el acceso cuando la periodicidad de un Centro de Trabajo adelanta el vencimiento (decisión del
/// 2026-12-24). La fecha la decide <see cref="ReglaBloqueoDeAcceso.VencimientoEfectivo"/>; aquí se prueba qué pares se le preguntan:
/// que la cota de la consulta no deja fuera ninguno y que el alcance y las exclusiones son los del acceso.
/// </summary>
public class VencimientosEnCentrosTests
{
    private static readonly DateOnly Hoy = new(2026, 6, 15);
    private static readonly DateOnly Emision = Hoy.AddMonths(-5);
    private static readonly DateOnly VencimientoPropio = Hoy.AddMonths(7);

    private readonly MundoAcreditaciones _mundo = new();
    private readonly TipoDocumento _tipo;
    private readonly Centro _centro;
    private readonly Trabajador _trabajador;

    public VencimientosEnCentrosTests()
    {
        _tipo = _mundo.Tipo(RequisitoDocumental.Si);
        _centro = _mundo.Centro("Planta Norte");
        _trabajador = _mundo.Trabajador();
    }

    // ---- La cota de emisión ----

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(6)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(24)]
    [InlineData(60)]
    [InlineData(1200)]
    [InlineData(95_000)]
    [InlineData(int.MaxValue)]
    public void La_cota_de_emision_nunca_deja_fuera_un_vencimiento_de_la_regla(int meses)
    {
        // Cuatro años seguidos: todos los finales de mes y un 29 de febrero (2028), que es donde sumar meses recorta el día.
        for (var emision = new DateOnly(2024, 12, 1); emision < new DateOnly(2028, 12, 31); emision = emision.AddDays(1))
        {
            var vencimiento = ReglaBloqueoDeAcceso.VencimientoEfectivo(
                new DocumentoParaAcceso(VigenciaDocumento.SinConfirmar, emision), meses)!.Value;

            // El rango más estrecho que contiene ese vencimiento es él mismo: si ahí cabe, cabe en cualquier otro que lo contenga.
            var primera = VencimientosEnCentros.PrimeraEmision(meses, vencimiento);
            var ultima = VencimientosEnCentros.UltimaEmision(meses, vencimiento);

            primera.Should().BeOnOrBefore(emision, "emitido el {0} vence el {1}", emision, vencimiento);
            ultima.Should().NotBeNull();
            ultima!.Value.Should().BeOnOrAfter(emision, "emitido el {0} vence el {1}", emision, vencimiento);
            if (vencimiento != DateOnly.MaxValue)
                (ultima.Value.DayNumber - primera.DayNumber).Should().BeLessThan(31, "la cota de un día es un mes, no todo el historial");
        }
    }

    [Fact]
    public void La_cota_se_ensancha_con_el_rango()
    {
        for (var dia = new DateOnly(2027, 12, 1); dia < new DateOnly(2028, 4, 1); dia = dia.AddDays(1))
        {
            VencimientosEnCentros.PrimeraEmision(12, dia).Should().BeOnOrBefore(VencimientosEnCentros.PrimeraEmision(12, dia.AddDays(1)));
            VencimientosEnCentros.UltimaEmision(12, dia)!.Value.Should().BeOnOrBefore(VencimientosEnCentros.UltimaEmision(12, dia.AddDays(1))!.Value);
        }
    }

    [Fact]
    public void La_cota_no_se_sale_de_las_fechas_representables()
    {
        VencimientosEnCentros.UltimaEmision(int.MaxValue, Hoy).Should().BeNull("ninguna emisión vence hoy con esa periodicidad");
        VencimientosEnCentros.PrimeraEmision(int.MaxValue, Hoy).Should().Be(DateOnly.MinValue);
        VencimientosEnCentros.UltimaEmision(12, DateOnly.MaxValue).Should().Be(DateOnly.MaxValue, "ahí satura la regla");
        VencimientosEnCentros.UltimaEmision(1, new DateOnly(1, 1, 31)).Should().BeNull();
        VencimientosEnCentros.PrimeraEmision(1, new DateOnly(1, 2, 28)).Should().Be(DateOnly.MinValue);
    }

    // ---- Qué se adelanta ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_periodicidad_del_Centro_adelanta_el_vencimiento_bloquee_o_no_el_acceso(bool bloquea)
    {
        var documento = Documentar(_trabajador);
        _mundo.Asignacion(_trabajador, _centro);
        Exigir(_centro, 6, bloquea: bloquea);

        var adelantados = await LeerAsync();

        var adelanto = adelantados.Should().ContainSingle().Which;
        adelanto.Key.Should().Be(documento.Id);
        adelanto.Value.Fecha.Should().Be(Emision.AddMonths(6));
        adelanto.Value.FechaDelDocumento.Should().Be(VencimientoPropio);
        adelanto.Value.Centros.Should().Equal(new CentroConPlazo(_centro.Id, "Planta Norte", Emision.AddMonths(6), _centro.ClienteId));
    }

    [Theory]
    [InlineData(12)] // El mismo día que el Documento: manda el Documento.
    [InlineData(24)] // Más tarde: la periodicidad nunca alarga.
    public async Task Una_periodicidad_que_no_acorta_no_adelanta_nada(int meses)
    {
        Documentar(_trabajador);
        _mundo.Asignacion(_trabajador, _centro);
        Exigir(_centro, meses);

        (await LeerAsync(hasta: DateOnly.MaxValue)).Should().BeEmpty();
    }

    [Fact]
    public async Task Varios_Centros_salen_por_fecha_nombre_e_Id_y_manda_el_mas_temprano()
    {
        Documentar(_trabajador);
        var masLargo = _mundo.Centro("Almacén");
        var mismoPlazo = _mundo.Centro("Báscula");
        foreach (var centro in new[] { masLargo, _centro, mismoPlazo })
            _mundo.Asignacion(_trabajador, centro);
        Exigir(masLargo, 7);
        Exigir(_centro, 6);
        Exigir(mismoPlazo, 6);

        var adelanto = (await LeerAsync(hasta: Hoy.AddYears(1))).Should().ContainSingle().Which.Value;

        adelanto.Centros.Select(c => c.CentroNombre).Should().Equal("Báscula", "Planta Norte", "Almacén");
        adelanto.Fecha.Should().Be(Emision.AddMonths(6));
    }

    [Fact]
    public async Task Un_documento_sin_confirmar_vence_en_el_Centro_y_uno_que_no_caduca_no()
    {
        _mundo.Asignacion(_trabajador, _centro);
        Exigir(_centro, 6);
        var sinConfirmar = Documentar(_trabajador, VigenciaDocumento.SinConfirmar);
        Documentar(_trabajador, VigenciaDocumento.NoCaduca);

        var adelanto = (await LeerAsync()).Should().ContainSingle().Which;

        adelanto.Key.Should().Be(sinConfirmar.Id);
        adelanto.Value.FechaDelDocumento.Should().BeNull();
    }

    [Fact]
    public async Task Una_renuncia_no_se_adelanta()
    {
        _tipo.EstablecerDatosAdicionales(DatosAdicionalesDocumento.Renuncia);
        var renuncia = Documentar(_trabajador);
        renuncia.EstablecerDatosAdicionales(_tipo, null, null, esRenuncia: true);
        _mundo.Asignacion(_trabajador, _centro);
        Exigir(_centro, 6);

        (await LeerAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Solo_salen_las_fechas_del_rango_pedido()
    {
        Documentar(_trabajador);
        _mundo.Asignacion(_trabajador, _centro);
        Exigir(_centro, 6);
        var fecha = Emision.AddMonths(6);

        (await LeerAsync(desde: fecha, hasta: fecha)).Should().ContainSingle("los dos extremos cuentan");
        (await LeerAsync(desde: fecha.AddDays(1), hasta: fecha.AddDays(20))).Should().BeEmpty();
        (await LeerAsync(desde: fecha.AddDays(-20), hasta: fecha.AddDays(-1))).Should().BeEmpty();
        (await LeerAsync(desde: null, hasta: fecha.AddYears(1))).Should().ContainSingle("sin cota inferior, lo ya vencido también avisa");
    }

    [Fact]
    public async Task Con_muchas_periodicidades_distintas_sale_lo_mismo_que_con_una_a_una()
    {
        Documentar(_trabajador);
        var plazos = new[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        foreach (var meses in plazos)
        {
            var centro = _mundo.Centro($"Centro {meses}");
            _mundo.Asignacion(_trabajador, centro);
            Exigir(centro, meses);
        }

        // Emitido hace 5 meses: con 1 a 3 meses venció antes del rango, y con 7 y 8 vence después.
        var adelanto = (await LeerAsync(desde: Hoy.AddMonths(-1), hasta: Hoy.AddMonths(1))).Should().ContainSingle().Which.Value;

        adelanto.Centros.Select(c => c.CentroNombre).Should().Equal("Centro 4", "Centro 5", "Centro 6");
    }

    // ---- En qué Centros se mira ----

    [Fact]
    public async Task Una_lista_vacia_de_Centros_visibles_es_ninguno_y_null_es_sin_restriccion()
    {
        Documentar(_trabajador);
        _mundo.Asignacion(_trabajador, _centro);
        Exigir(_centro, 6);

        (await LeerAsync(centrosVisibles: [])).Should().BeEmpty();
        (await LeerAsync(centrosVisibles: null)).Should().ContainSingle();
        (await LeerAsync(centrosVisibles: [_centro.Id])).Should().ContainSingle();
    }

    [Fact]
    public async Task Un_Centro_no_visible_ni_se_nombra_ni_mueve_la_fecha()
    {
        Documentar(_trabajador);
        var oculto = _mundo.Centro("Oculto");
        _mundo.Asignacion(_trabajador, oculto);
        _mundo.Asignacion(_trabajador, _centro);
        Exigir(oculto, 3);
        Exigir(_centro, 6);

        var adelanto = (await LeerAsync(centrosVisibles: [_centro.Id])).Should().ContainSingle().Which.Value;

        adelanto.Fecha.Should().Be(Emision.AddMonths(6));
        adelanto.Centros.Should().ContainSingle().Which.CentroId.Should().Be(_centro.Id);
    }

    [Theory]
    [InlineData("sin Asignación")]
    [InlineData("Asignación terminada")]
    [InlineData("no incluido")]
    [InlineData("sin periodicidad")]
    [InlineData("Tipo archivado")]
    [InlineData("Centro sin gestión CAE")]
    [InlineData("Centro eliminado")]
    public async Task No_adelanta_un_Centro_que_no_pide_nada_a_ese_Trabajador(string motivo)
    {
        Documentar(_trabajador);
        if (motivo != "sin Asignación")
        {
            var asignacion = _mundo.Asignacion(_trabajador, _centro);
            if (motivo == "Asignación terminada") asignacion.DarDeBaja(asignacion.FechaAlta.AddDays(1));
        }
        Exigir(_centro, motivo == "sin periodicidad" ? null : 6, incluido: motivo != "no incluido");
        if (motivo == "Tipo archivado") _tipo.Archivar(null);
        if (motivo == "Centro sin gestión CAE") _centro.EstablecerGestionCae(ModalidadGestionCae.SinGestionCae);
        // El filtro global de la base oculta los eliminados: aquí se representa su resultado, una fila que el conjunto no devuelve.
        if (motivo == "Centro eliminado") _mundo.CentrosContexto.ListaCentros.Remove(_centro);

        (await LeerAsync()).Should().BeEmpty(motivo);
    }

    [Fact]
    public async Task Un_documento_de_Empresa_se_adelanta_en_sus_Centros_aunque_no_tenga_Trabajadores_asignados()
    {
        var tipoEmpresa = _mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Empresa, "Seguro RC");
        var documento = DocumentarEmpresa(tipoEmpresa);
        var propio = _mundo.Centro("Propio", _mundo.EmpresaId);
        Exigir(propio, 6, tipoEmpresa);
        // De otra Empresa y sin nadie asignado: no le pide nada.
        Exigir(_centro, 3, tipoEmpresa);

        var adelanto = (await LeerAsync()).Should().ContainSingle().Which;

        adelanto.Key.Should().Be(documento.Id);
        adelanto.Value.Centros.Should().ContainSingle().Which.CentroId.Should().Be(propio.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_documento_de_Empresa_se_adelanta_donde_tiene_asignado_a_un_Trabajador(bool deSubcontrata)
    {
        var tipoEmpresa = _mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Empresa, "Seguro RC");
        var documento = DocumentarEmpresa(tipoEmpresa);
        _mundo.Asignacion(deSubcontrata ? _mundo.TrabajadorDeSubcontrata() : _trabajador, _centro);
        Exigir(_centro, 6, tipoEmpresa);

        (await LeerAsync()).Should().ContainSingle().Which.Key.Should().Be(documento.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_documento_de_Empresa_no_se_adelanta_donde_solo_trabajan_otras_o_ya_no_trabaja_nadie_suyo(bool suyoDadoDeBaja)
    {
        var tipoEmpresa = _mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Empresa, "Seguro RC");
        DocumentarEmpresa(tipoEmpresa);
        var asignado = suyoDadoDeBaja ? _trabajador : Trabajador.DeEmpresa(Guid.NewGuid(), "Eva", "Demo", "12345678Z");
        if (!suyoDadoDeBaja)
            _mundo.TrabajadoresContexto.ListaTrabajadores.Add(asignado);
        var asignacion = new Domain.Asignaciones.Asignacion(asignado.Id, _centro.Id, Hoy.AddMonths(-1));
        _mundo.AsignacionesContexto.ListaAsignaciones.Add(asignacion);
        if (suyoDadoDeBaja)
            asignacion.DarDeBaja(Hoy.AddDays(-1));
        Exigir(_centro, 6, tipoEmpresa);

        (await LeerAsync()).Should().BeEmpty();
    }

    private Documento Documentar(Trabajador trabajador, VigenciaDocumento? vigencia = null)
    {
        var documento = Documento.DeTrabajador(trabajador.Id, _tipo.Id, Emision, vigencia ?? VigenciaDocumento.VenceEl(VencimientoPropio));
        _mundo.DocumentosContexto.ListaDocumentos.Add(documento);
        return documento;
    }

    private Documento DocumentarEmpresa(TipoDocumento tipo)
    {
        var documento = Documento.DeEmpresa(_mundo.EmpresaId, tipo.Id, Emision, VigenciaDocumento.VenceEl(VencimientoPropio));
        _mundo.DocumentosContexto.ListaDocumentos.Add(documento);
        return documento;
    }

    private void Exigir(Centro centro, int? meses, TipoDocumento? tipo = null, bool incluido = true, bool bloquea = false) =>
        _mundo.TiposDocumentoContexto.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(
            (tipo ?? _tipo).Id, centro.Id, incluido, periodicidadEspecialMeses: meses, bloqueaAcceso: bloquea));

    private Task<IReadOnlyDictionary<Guid, VencimientoAdelantado>> LeerAsync(
        IReadOnlyList<Guid>? centrosVisibles = null, DateOnly? desde = null, DateOnly? hasta = null) =>
        VencimientosEnCentros.LeerAdelantadosAsync(
            _mundo.DocumentosContexto.Documentos.Operativos().Where(d => d.TrabajadorId != null),
            _mundo.DocumentosContexto.Documentos.Operativos().Where(d => d.EmpresaId != null),
            _mundo.TiposDocumentoContexto, _mundo.AsignacionesContexto, _mundo.CentrosContexto, _mundo.TrabajadoresContexto,
            centrosVisibles, desde, hasta ?? Hoy.AddDays(45), CancellationToken.None);
}
