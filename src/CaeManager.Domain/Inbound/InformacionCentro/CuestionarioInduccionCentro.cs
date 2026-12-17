using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.InformacionCentro;

/// <summary>Una pregunta de respuesta única. Los índices empiezan en cero.</summary>
public sealed record PreguntaInduccion(string Enunciado, IReadOnlyList<string> Opciones, int RespuestaCorrecta);

/// <summary>La nota es independiente del acuse de la Empresa contratista y de la autorización en portería.</summary>
public sealed record ResultadoInduccion(Guid CuestionarioId, Guid VersionInformacionId, int Aciertos, int Total, int NotaMinimaPorcentaje)
{
    public decimal Porcentaje => 100m * Aciertos / Total;
    public bool SuperaMinimo => 100L * Aciertos >= (long)NotaMinimaPorcentaje * Total;
}

/// <summary>IN-25. Cada revisión del cuestionario N3 se refiere a una única versión publicada por el Tenant TCE.</summary>
public sealed class CuestionarioInduccionCentro : EntidadConTenant, IPropiedadesSensiblesAuditoria
{
    public const int MaximoPreguntas = 100;
    public const int MaximoOpciones = 10;
    public const int LongitudEnunciado = 600;
    public const int LongitudOpcion = 300;

    public Guid VersionInformacionId { get; private set; }
    public int Revision { get; private set; }
    public Guid? AnteriorId { get; private set; }
    public int NotaMinimaPorcentaje { get; private set; }
    public Guid ConfiguradoPorUsuarioId { get; private set; }
    public DateTime ConfiguradoEnUtc { get; private set; }
    public IReadOnlyList<PreguntaInduccion> Preguntas { get; private set; } = [];

    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria => [nameof(Preguntas)];

    private CuestionarioInduccionCentro() { }

    public static CuestionarioInduccionCentro Configurar(DocumentoInformacionCentro documento, Guid versionVista,
        int notaMinimaPorcentaje, IReadOnlyList<PreguntaInduccion> preguntas, Guid usuarioId, DateTime ahoraUtc,
        CuestionarioInduccionCentro? anterior = null)
    {
        ArgumentNullException.ThrowIfNull(documento);
        ArgumentNullException.ThrowIfNull(preguntas);
        if (documento.EstaEliminado || documento.VersionVigente.Id != versionVista || versionVista == Guid.Empty)
            throw new InvalidOperationException("Revisa la versión publicada del documento del Centro.");
        if (anterior is not null && (anterior.VersionInformacionId != versionVista || anterior.TenantId != documento.TenantId))
            throw new InvalidOperationException("La revisión anterior no corresponde a esta versión del documento.");
        if (usuarioId == Guid.Empty || ahoraUtc.Kind != DateTimeKind.Utc || ahoraUtc < documento.VersionVigente.PublicadaEnUtc
            || anterior is not null && ahoraUtc < anterior.ConfiguradoEnUtc)
            throw new ArgumentException("Revisa el autor y la fecha de configuración del cuestionario.");
        if (notaMinimaPorcentaje is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(notaMinimaPorcentaje));
        if (preguntas.Count is < 1 or > MaximoPreguntas)
            throw new ArgumentException($"Indica entre 1 y {MaximoPreguntas} preguntas.", nameof(preguntas));

        var enunciados = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var copia = new List<PreguntaInduccion>(preguntas.Count);
        foreach (var pregunta in preguntas)
        {
            if (pregunta?.Opciones is not { Count: >= 2 and <= MaximoOpciones } opciones
                || pregunta.RespuestaCorrecta < 0 || pregunta.RespuestaCorrecta >= opciones.Count)
                throw new ArgumentException("Revisa las opciones y la respuesta correcta de cada pregunta.", nameof(preguntas));
            var enunciado = Texto(pregunta.Enunciado, LongitudEnunciado);
            if (!enunciados.Add(enunciado))
                throw new ArgumentException("Hay preguntas repetidas.", nameof(preguntas));
            var alternativas = opciones.Select(o => Texto(o, LongitudOpcion)).ToList();
            if (alternativas.Distinct(StringComparer.OrdinalIgnoreCase).Count() != alternativas.Count)
                throw new ArgumentException("Hay opciones repetidas en una pregunta.", nameof(preguntas));
            copia.Add(new(enunciado, alternativas.AsReadOnly(), pregunta.RespuestaCorrecta));
        }

        return new CuestionarioInduccionCentro
        {
            VersionInformacionId = versionVista,
            Revision = checked((anterior?.Revision ?? 0) + 1),
            AnteriorId = anterior?.Id,
            NotaMinimaPorcentaje = notaMinimaPorcentaje,
            Preguntas = copia.AsReadOnly(),
            ConfiguradoPorUsuarioId = usuarioId,
            ConfiguradoEnUtc = ahoraUtc
        };
    }

    /// <summary>Contrasta la revisión vista con la última disponible. Exige una respuesta por pregunta.</summary>
    public ResultadoInduccion Evaluar(DocumentoInformacionCentro documento, Guid cuestionarioVisto, IReadOnlyList<int> respuestas)
    {
        ArgumentNullException.ThrowIfNull(documento);
        ArgumentNullException.ThrowIfNull(respuestas);
        if (Id != cuestionarioVisto || documento.EstaEliminado || documento.VersionVigente.Id != VersionInformacionId
            || (TenantId != Guid.Empty && TenantId != documento.TenantId))
            throw new InvalidOperationException("El cuestionario o la información del Centro han cambiado.");
        if (respuestas.Count != Preguntas.Count)
            throw new ArgumentException("Responde una vez a cada pregunta.", nameof(respuestas));
        var aciertos = 0;
        for (var i = 0; i < Preguntas.Count; i++)
        {
            var pregunta = Preguntas[i];
            var respuesta = respuestas[i];
            if (respuesta < 0 || respuesta >= pregunta.Opciones.Count)
                throw new ArgumentException("Selecciona una de las opciones de la pregunta.", nameof(respuestas));
            if (respuesta == pregunta.RespuestaCorrecta)
                aciertos++;
        }
        return new(Id, VersionInformacionId, aciertos, Preguntas.Count, NotaMinimaPorcentaje);
    }

    private static string Texto(string? texto, int maximo)
    {
        var limpio = texto?.Trim() ?? string.Empty;
        if (limpio.Length == 0 || limpio.Length > maximo || limpio.Any(char.IsControl))
            throw new ArgumentException($"Cada texto debe tener entre 1 y {maximo} caracteres y ocupar una línea.");
        return limpio;
    }
}
