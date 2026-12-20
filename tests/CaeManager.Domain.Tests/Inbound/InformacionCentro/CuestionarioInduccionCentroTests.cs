using CaeManager.Domain.Inbound.InformacionCentro;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.InformacionCentro;

public class CuestionarioInduccionCentroTests
{
    private static readonly DateTime Ahora = new(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Usuario = Guid.NewGuid();
    private static readonly DateOnly Hoy = DateOnly.FromDateTime(Ahora);

    private static DocumentoInformacionCentro Publicar() => DocumentoInformacionCentro.Publicar(
        Guid.NewGuid(), "Instrucciones", TipoInformacionCentro.InformacionRiesgos, ModalidadAcuseInformacion.Leido,
        new("demo/centro.pdf", "centro.pdf", new string('a', 64)), Usuario, Ahora, Hoy);

    private static PreguntaInduccion Pregunta(string texto) => new(texto, ["Uno", "Dos"], 0);

    private static CuestionarioInduccionCentro Preparar(DocumentoInformacionCentro documento,
        int minimo = 80, CuestionarioInduccionCentro? anterior = null) =>
        CuestionarioInduccionCentro.Configurar(documento, documento.VersionVigente.Id, minimo,
            [Pregunta("A"), Pregunta("B"), Pregunta("C")], Usuario, Ahora.AddHours(1), anterior);

    [Theory]
    [InlineData(66, true)]
    [InlineData(67, false)]
    [InlineData(100, false)]
    public void La_nota_minima_se_aplica_sin_redondear_ni_acumular_aciertos_de_otro_intento(int minimo, bool supera)
    {
        var documento = Publicar();
        var prueba = Preparar(documento, minimo);
        var parcial = prueba.Evaluar(documento, prueba.Id, [0, 1, 0]);
        parcial.SuperaMinimo.Should().Be(supera);
        parcial.Porcentaje.Should().Be(200m / 3);
        prueba.Evaluar(documento, prueba.Id, [0, 0, 0]).SuperaMinimo.Should().BeTrue();
        prueba.Evaluar(documento, prueba.Id, [1, 1, 1]).SuperaMinimo.Should().BeFalse();
        parcial.Aciertos.Should().Be(2);
    }

    [Fact]
    public void Una_revision_o_un_PDF_nuevo_exige_otra_lectura_sin_alterar_el_resultado_anterior()
    {
        var documento = Publicar();
        var primera = Preparar(documento, 60);
        var intento = primera.Evaluar(documento, primera.Id, [0, 0, 1]);
        var segunda = Preparar(documento, 100, primera);
        segunda.Revision.Should().Be(2);
        segunda.AnteriorId.Should().Be(primera.Id);
        segunda.Evaluar(documento, segunda.Id, [0, 0, 1]).SuperaMinimo.Should().BeFalse();
        FluentActions.Invoking(() => segunda.Evaluar(documento, primera.Id, [0, 0, 1])).Should().Throw<InvalidOperationException>();
        documento.PublicarVersion(new("demo/v2.pdf", "v2.pdf", new string('b', 64)), "Nueva instrucción", Usuario, Ahora.AddHours(1), Hoy);
        FluentActions.Invoking(() => segunda.Evaluar(documento, segunda.Id, [0, 0, 0])).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => Preparar(documento, 90, segunda)).Should().Throw<InvalidOperationException>();
        Preparar(documento).Revision.Should().Be(1);
        intento.SuperaMinimo.Should().BeTrue();
        intento.VersionInformacionId.Should().Be(primera.VersionInformacionId);
    }

    [Fact]
    public void La_revision_conserva_sus_preguntas_y_las_opciones_en_el_orden_original()
    {
        var documento = Publicar();
        string[] opciones = [" Uno ", "Dos"];
        PreguntaInduccion[] preguntas = [new(" Pregunta ", opciones, 1)];
        var prueba = CuestionarioInduccionCentro.Configurar(documento, documento.VersionVigente.Id, 100, preguntas, Usuario, Ahora);
        opciones[1] = "Tres";
        preguntas[0] = Pregunta("Otra");
        prueba.Preguntas.Single().Enunciado.Should().Be("Pregunta");
        prueba.Preguntas.Single().Opciones.Should().Equal("Uno", "Dos");
        prueba.Evaluar(documento, prueba.Id, [1]).SuperaMinimo.Should().BeTrue();
        foreach (int[] respuestas in new int[][] { [], [0, 1], [-1], [2] })
            FluentActions.Invoking(() => prueba.Evaluar(documento, prueba.Id, respuestas)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Se_rechazan_cuestionarios_incompletos_ambiguos_o_sin_autor()
    {
        var documento = Publicar();
        CuestionarioInduccionCentro Crear(params PreguntaInduccion[] preguntas) => CuestionarioInduccionCentro.Configurar(
            documento, documento.VersionVigente.Id, 80, preguntas, Usuario, Ahora);
        foreach (var preguntas in new PreguntaInduccion[][]
        {
            [], [null!], [Pregunta(" ")], [Pregunta("A"), Pregunta("a ")],
            [new("Pregunta", ["A", " a "], 0)], [new("Pregunta", ["A"], 0)],
            [new("Pregunta", ["A", "B"], 2)], [new("Pregunta", ["A", " "], 0)],
            Enumerable.Range(0, 101).Select(i => Pregunta(i.ToString())).ToArray()
        })
            FluentActions.Invoking(() => Crear(preguntas)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Preparar(documento, 0)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => Preparar(documento, 101)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => CuestionarioInduccionCentro.Configurar(documento, documento.VersionVigente.Id, 80,
            [Pregunta("A")], Guid.Empty, Ahora)).Should().Throw<ArgumentException>();
    }
}
