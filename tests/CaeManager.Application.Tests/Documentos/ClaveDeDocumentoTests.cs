using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using FluentAssertions;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>
/// El peor estado de un propietario sale de dos sitios: la clave mínima de sus documentos, que va en el SQL de los listados
/// (<see cref="EstadoDocumentalFiltro.ClaveDeDocumento"/>), y la calculadora de dominio documento a documento. Se cotejan con todos
/// los conjuntos de hasta tres documentos sobre las fechas frontera.
/// </summary>
public class ClaveDeDocumentoTests
{
    private const int UmbralRojo = 7;
    private const int UmbralAmbar = 30;
    private static readonly DateOnly Hoy = new(2026, 12, 24);

    private static readonly VigenciaDocumento[] Vigencias =
    [
        VigenciaDocumento.VenceEl(Hoy.AddDays(-1)),
        VigenciaDocumento.VenceEl(Hoy),
        VigenciaDocumento.VenceEl(Hoy.AddDays(UmbralRojo)),
        VigenciaDocumento.VenceEl(Hoy.AddDays(UmbralRojo + 1)),
        VigenciaDocumento.VenceEl(Hoy.AddDays(UmbralAmbar)),
        VigenciaDocumento.VenceEl(Hoy.AddDays(UmbralAmbar + 1)),
        VigenciaDocumento.Rehidratar(EstadoVigenciaDocumento.SinConfirmar, null),
        VigenciaDocumento.Rehidratar(EstadoVigenciaDocumento.NoCaduca, null)
    ];

    [Fact]
    public void Una_fecha_anterior_en_tolerancia_no_oculta_un_vencido_de_otro_tipo()
    {
        var mensual = DocumentoCon(VigenciaDocumento.VenceEl(Hoy.AddDays(-7)));
        var otro = DocumentoCon(VigenciaDocumento.VenceEl(Hoy.AddDays(-1)));
        var parametros = new ParametrosVigencia(new ParametroSistema(UmbralAmbar, UmbralRojo), [mensual.TipoDocumentoId]);
        var clave = EstadoDocumentalFiltro.ClaveDeDocumento(Hoy, Hoy.AddDays(UmbralRojo), Hoy.AddDays(UmbralAmbar), parametros).Compile();

        EstadoDocumentalFiltro.EstadoDeClave(clave(mensual)).Should().Be(EstadoDocumento.EnToleranciaMensual);
        EstadoDocumentalFiltro.EstadoDeClave(Math.Min(clave(mensual), clave(otro))).Should().Be(EstadoDocumento.Vencido);
        EstadoDocumentalFiltro.ClavesDeOrden(nameof(EstadoDocumento.EnToleranciaMensual)).Should().Equal(clave(mensual));
    }

    [Fact]
    public void La_clave_minima_es_la_del_peor_estado_de_los_documentos()
    {
        var clave = EstadoDocumentalFiltro.ClaveDeDocumento(Hoy, Hoy.AddDays(UmbralRojo), Hoy.AddDays(UmbralAmbar)).Compile();
        var documentos = Vigencias.Select(DocumentoCon).ToList();
        var conjuntos =
            (from a in documentos from b in documentos from c in documentos select new[] { a, b, c }).ToList();
        conjuntos.Should().HaveCount(512);

        foreach (var conjunto in conjuntos)
        {
            var peor = conjunto
                .Select(d => CalculadoraEstadoDocumento.Calcular(d.EstadoVigencia, d.FechaVencimiento, Hoy, UmbralAmbar, UmbralRojo))
                .MinBy(estado => EstadoDocumentalFiltro.ClaveOrden(estado));

            conjunto.Min(clave).Should().Be(EstadoDocumentalFiltro.ClaveOrden(peor));
            EstadoDocumentalFiltro.EstadoDeClave(conjunto.Min(clave)).Should().Be(peor);
        }
    }

    [Fact]
    public void Sin_documentos_cuenta_como_sin_caducidad()
    {
        EstadoDocumentalFiltro.EstadoDeClave(null).Should().Be(EstadoDocumento.SinCaducidad);
        EstadoDocumentalFiltro.ClaveSinCaducidad.Should().Be(EstadoDocumentalFiltro.ClaveOrden(EstadoDocumento.SinCaducidad));
    }

    [Fact]
    public void Con_faltantes_la_clave_se_desplaza_y_el_vencido_pasa_a_ser_el_que_solo_avisa()
    {
        EstadoDocumentalFiltro.ClaveVencidoSinBloqueo.Should().Be(
            EstadoDocumentalFiltro.ClaveOrden(EstadoDocumento.Vencido) + EstadoDocumentalFiltro.DesplazamientoConFaltantes);
        foreach (var estado in new[]
                 {
                     EstadoDocumento.Urgente, EstadoDocumento.Proximo, EstadoDocumento.SinConfirmar, EstadoDocumento.Vigente,
                     EstadoDocumento.SinCaducidad
                 })
            EstadoDocumentalFiltro.ClaveOrdenConFaltantes(estado).Should().Be(
                EstadoDocumentalFiltro.ClaveOrden(estado) + EstadoDocumentalFiltro.DesplazamientoConFaltantes);
    }

    private static Documento DocumentoCon(VigenciaDocumento vigencia) =>
        Documento.DeTrabajador(Guid.NewGuid(), Guid.NewGuid(), Hoy.AddDays(-100), vigencia);
}