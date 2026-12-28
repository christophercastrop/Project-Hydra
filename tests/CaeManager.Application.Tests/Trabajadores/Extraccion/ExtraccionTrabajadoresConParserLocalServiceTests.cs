using CaeManager.Application.Common;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Application.Tests.DocumentosIa;
using CaeManager.Application.Trabajadores.Extraccion;
using CaeManager.Domain.Common;
using CaeManager.Domain.DocumentosIa;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Trabajadores.Extraccion;

/// <summary>
/// El compositor solo llama a la IA cuando el parser local no cuadra. La IA es un doble que cuenta
/// llamadas: lo que se mide es el envío o no del documento al proveedor, no lo que devuelva.
/// </summary>
public class ExtraccionTrabajadoresConParserLocalServiceTests
{
    private static readonly byte[] Pdf = [1, 2, 3];

    private static readonly TrabajadorExtraidoDto DeLaIa = new("ANA", "RUIZ SANZ", "00000000T");
    private static readonly TrabajadorExtraidoDto DelParser = new("JUAN", "GARCIA LOPEZ", "12345678Z");

    [Fact]
    public async Task Si_el_parser_cuadra_se_usa_su_resultado_y_la_ia_no_recibe_el_documento()
    {
        var ia = new IaFalsa(Result.Exito<IReadOnlyList<TrabajadorExtraidoDto>>([DeLaIa]));
        var servicio = Crear(new ParserFalso(new ResultadoExtraccionLocal([DelParser], Motivo: null)), ia);

        var resultado = await servicio.ExtraerAsync(Pdf);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Equal(DelParser);
        ia.Llamadas.Should().Be(0);
    }

    [Fact]
    public async Task Si_el_parser_no_cuadra_se_llama_a_la_ia_una_vez_y_se_devuelve_su_resultado()
    {
        var ia = new IaFalsa(Result.Exito<IReadOnlyList<TrabajadorExtraidoDto>>([DeLaIa]));
        var servicio = Crear(new ParserFalso(ResultadoExtraccionLocal.NoCuadra(MotivoNoCuadra.IdentificadorInvalido)), ia);

        var resultado = await servicio.ExtraerAsync(Pdf);

        resultado.Valor.Should().Equal(DeLaIa);
        ia.Llamadas.Should().Be(1);
        ia.UltimoContenido.Should().BeSameAs(Pdf);
    }

    [Fact]
    public async Task Un_fallo_de_la_ia_de_respaldo_se_propaga_tal_cual()
    {
        var fallo = Result.Fallo<IReadOnlyList<TrabajadorExtraidoDto>>(Error.Crear("ExtraccionTrabajadores.NoConfigurado", "No disponible."));
        var servicio = Crear(new ParserFalso(ResultadoExtraccionLocal.NoCuadra(MotivoNoCuadra.SinTexto)), new IaFalsa(fallo));

        var resultado = await servicio.ExtraerAsync(Pdf);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("ExtraccionTrabajadores.NoConfigurado");
    }

    [Theory]
    [MemberData(nameof(TodosLosMotivos))]
    public async Task Cada_motivo_de_no_cuadra_manda_el_documento_a_la_ia(MotivoNoCuadra motivo)
    {
        var ia = new IaFalsa(Result.Exito<IReadOnlyList<TrabajadorExtraidoDto>>([]));
        var servicio = Crear(new ParserFalso(ResultadoExtraccionLocal.NoCuadra(motivo)), ia);

        await servicio.ExtraerAsync(Pdf);

        ia.Llamadas.Should().Be(1, $"«{motivo}» significa que el parser no se fía de su lectura");
    }

    [Fact]
    public async Task Si_el_parser_lanza_una_excepcion_se_lee_con_ia_en_vez_de_dejar_el_documento_sin_lectura()
    {
        var ia = new IaFalsa(Result.Exito<IReadOnlyList<TrabajadorExtraidoDto>>([DeLaIa]));
        var servicio = Crear(new ParserQueLanza(), ia);

        var resultado = await servicio.ExtraerAsync(Pdf);

        resultado.Valor.Should().Equal(DeLaIa);
        ia.Llamadas.Should().Be(1);
    }

    [Fact]
    public async Task Un_parser_que_cuadra_con_cero_trabajadores_se_trata_como_no_cuadra_por_el_propio_parser()
    {
        // El contrato: «cuadra» nunca viene con lista vacía (el parser devuelve SinTrabajadores). Se comprueba
        // con el parser real sobre una página con cabecera y sin filas.
        var ia = new IaFalsa(Result.Exito<IReadOnlyList<TrabajadorExtraidoDto>>([DeLaIa]));
        var parser = TablaSinteticaPdf.ParserSobre(TablaSinteticaPdf.Pagina(1, TablaSinteticaPdf.CabeceraCombinada(750)));

        var resultado = await Crear(parser, ia).ExtraerAsync(Pdf);

        resultado.Valor.Should().Equal(DeLaIa);
        ia.Llamadas.Should().Be(1);
    }

    [Fact]
    public async Task Con_el_parser_real_una_tabla_que_cuadra_no_llama_a_la_ia_y_una_que_no_cuadra_si()
    {
        var ia = new IaFalsa(Result.Exito<IReadOnlyList<TrabajadorExtraidoDto>>([DeLaIa]));
        var dni = TablaSinteticaPdf.Dni(12345678);
        var cuadra = TablaSinteticaPdf.ParserSobre(TablaSinteticaPdf.Pagina(1,
            TablaSinteticaPdf.CabeceraCombinada(750),
            TablaSinteticaPdf.FilaCombinada(720, "281234567890", dni, "GARCIA LOPEZ, JUAN")));
        var noCuadra = TablaSinteticaPdf.ParserSobre(TablaSinteticaPdf.Pagina(1,
            TablaSinteticaPdf.CabeceraCombinada(750),
            TablaSinteticaPdf.FilaCombinada(720, "281234567890", TablaSinteticaPdf.ConLetraErronea(dni), "GARCIA LOPEZ, JUAN")));

        var local = await Crear(cuadra, ia).ExtraerAsync(Pdf);
        ia.Llamadas.Should().Be(0);
        local.Valor.Should().ContainSingle().Which.Dni.Should().Be(dni);

        await Crear(noCuadra, ia).ExtraerAsync(Pdf);
        ia.Llamadas.Should().Be(1);
    }

    [Fact]
    public void Anadir_un_motivo_obliga_a_decidir_aqui_que_documento_lo_provoca()
    {
        // Cada motivo tiene su caso en ExtractorTrabajadoresLocalServiceTests; al añadir uno, súbelo aquí y allí.
        Enum.GetValues<MotivoNoCuadra>().Should().HaveCount(14);
    }

    public static IEnumerable<object[]> TodosLosMotivos() =>
        Enum.GetValues<MotivoNoCuadra>().Where(m => m != MotivoNoCuadra.PaginasIncompletas).Select(m => new object[] { m });

    /// <summary>La IA leería el mismo archivo incompleto, y con parte del listado se propondrían bajas de quien sí está.</summary>
    [Fact]
    public async Task Un_listado_al_que_le_faltan_paginas_no_se_manda_a_la_IA_ni_se_da_por_leido()
    {
        var ia = new IaFalsa(Result.Exito<IReadOnlyList<TrabajadorExtraidoDto>>([DeLaIa]));
        var reservas = new ReservaLecturasIaFalsa();

        var resultado = await Crear(new ParserFalso(ResultadoExtraccionLocal.NoCuadra(MotivoNoCuadra.PaginasIncompletas)), ia, reservas).ExtraerAsync(Pdf);

        resultado.Error.Codigo.Should().Be(ErroresLecturaPdf.PaginasIncompletas);
        ia.Llamadas.Should().Be(0);
        reservas.Reservas.Should().Be(0);
    }

    [Fact]
    public async Task Lo_que_resuelve_el_parser_local_no_ocupa_una_lectura_de_pago()
    {
        var reservas = new ReservaLecturasIaFalsa { Limite = LimitesLecturasIa.DelTenant() };
        var cuadra = new ParserFalso(new ResultadoExtraccionLocal([new TrabajadorExtraidoDto("Ana", "Pérez", "12345678Z")], Motivo: null));

        (await Crear(cuadra, new IaFalsa(Result.Exito<IReadOnlyList<TrabajadorExtraidoDto>>([])), reservas).ExtraerAsync(Pdf))
            .EsExitoso.Should().BeTrue();
        reservas.Auditorias.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_lecturas_disponibles_no_se_llama_a_la_ia()
    {
        var reservas = new ReservaLecturasIaFalsa { Limite = LimitesLecturasIa.DelTenant() };
        var ia = new IaFalsa(Result.Exito<IReadOnlyList<TrabajadorExtraidoDto>>([]));

        (await Crear(NoCuadra(), ia, reservas).ExtraerAsync(Pdf)).Error.Codigo.Should().Be(LimitesLecturasIa.CodigoTenant);

        ia.Llamadas.Should().Be(0);
    }

    [Theory]
    [InlineData(null, "anthropic", 0.02, true)]
    [InlineData("ExtraccionTrabajadores.RespuestaInvalida", "ninguno", 0.02, true)]
    [InlineData("ExtraccionTrabajadores.TiempoAgotado", "ninguno", null, true)]
    [InlineData("ExtraccionTrabajadores.ErrorApi", "ninguno", null, true)]
    [InlineData("ExtraccionTrabajadores.RespuestaIncompleta", "ninguno", 0.0, true)]
    [InlineData("ExtraccionTrabajadores.NoProcesada", "ninguno", null, false)]
    [InlineData("ExtraccionTrabajadores.NoConfigurado", "ninguno", null, false)]
    public async Task La_lectura_de_pago_queda_en_la_auditoria_del_documento_con_su_coste(
        string? codigoFallo, string proveedor, double? coste, bool cuenta)
    {
        var documentoId = Guid.NewGuid();
        var reservas = new ReservaLecturasIaFalsa();
        var respuesta = codigoFallo is null
            ? Result.Exito<IReadOnlyList<TrabajadorExtraidoDto>>([])
            : Result.Fallo<IReadOnlyList<TrabajadorExtraidoDto>>(Error.Crear(codigoFallo, "No se pudo leer."));

        await Crear(NoCuadra(), new IaFalsa(respuesta, (decimal?)coste), reservas).ExtraerAsync(Pdf, documentoId: documentoId);

        var auditoria = reservas.Auditorias.Should().ContainSingle().Subject;
        auditoria.DocumentoId.Should().Be(documentoId);
        auditoria.TipoEsperado.Should().Be(AuditoriaExtraccionIa.TipoListadoDePersonal);
        auditoria.ProveedorCodigo.Should().Be(proveedor);
        auditoria.ProveedoresInvocados.Should().Be("anthropic");
        auditoria.CosteEstimado.Should().Be(!cuenta ? 0m : coste is 0.0 ? null : (decimal?)coste);
        AuditoriaExtraccionIa.CuentaComoLectura.Compile()(auditoria).Should().Be(cuenta);
    }

    [Fact]
    public async Task Un_fallo_al_cerrar_la_auditoria_no_pierde_una_lectura_ya_pagada()
    {
        var reservas = new ReservaLecturasIaFalsa { FalloAlCompletar = new TimeoutException() };

        (await Crear(NoCuadra(), new IaFalsa(Result.Exito<IReadOnlyList<TrabajadorExtraidoDto>>([])), reservas).ExtraerAsync(Pdf))
            .EsExitoso.Should().BeTrue();
        AuditoriaExtraccionIa.CuentaComoLectura.Compile()(reservas.Auditorias.Single()).Should().BeTrue();
    }

    /// <summary>Sin turno el listado no se ha leído: pagar por él sería pagar por lo que se leerá gratis un rato después.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_turno_para_leer_no_se_recurre_a_la_IA_y_el_analisis_se_repite(bool sinTurno)
    {
        Exception causa = sinTurno ? new PresupuestoMemoriaAgotadoException() : new EntradaPdfRetenidaException();
        var ia = new IaFalsa(Result.Exito<IReadOnlyList<TrabajadorExtraidoDto>>([]));
        var reservas = new ReservaLecturasIaFalsa();

        var leer = () => Crear(new ParserQueLanza(causa), ia, reservas).ExtraerAsync(Pdf);

        (await leer.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(causa);
        ia.Llamadas.Should().Be(0);
        reservas.Reservas.Should().Be(0);
    }

    private static ParserFalso NoCuadra() => new(ResultadoExtraccionLocal.NoCuadra(MotivoNoCuadra.PdfNoLegible));

    private static ExtraccionTrabajadoresConParserLocalService Crear(IExtractorTrabajadoresLocal parser, ILecturaDeTrabajadoresDePago ia, ReservaLecturasIaFalsa? reservas = null) =>
        new(parser, ia, reservas ?? new ReservaLecturasIaFalsa(), NullLogger<ExtraccionTrabajadoresConParserLocalService>.Instance);

    private sealed class ParserFalso(ResultadoExtraccionLocal resultado) : IExtractorTrabajadoresLocal
    {
        public Task<ResultadoExtraccionLocal> ExtraerAsync(byte[] contenidoPdf, CancellationToken cancellationToken = default) => Task.FromResult(resultado);
    }

    private sealed class ParserQueLanza(Exception? causa = null) : IExtractorTrabajadoresLocal
    {
        public Task<ResultadoExtraccionLocal> ExtraerAsync(byte[] contenidoPdf, CancellationToken cancellationToken = default) =>
            throw causa ?? new InvalidOperationException("PDF malformado con texto del documento");
    }

    private sealed class IaFalsa(Result<IReadOnlyList<TrabajadorExtraidoDto>> respuesta, decimal? coste = null) : ILecturaDeTrabajadoresDePago
    {
        public int Llamadas { get; private set; }
        public byte[]? UltimoContenido { get; private set; }

        public Task<LecturaDeTrabajadoresDePago> LeerAsync(byte[] contenidoPdf, CancellationToken cancellationToken = default)
        {
            Llamadas++;
            UltimoContenido = contenidoPdf;
            return Task.FromResult(new LecturaDeTrabajadoresDePago(respuesta, "anthropic", coste, "modelo", "peticion"));
        }
    }
}
