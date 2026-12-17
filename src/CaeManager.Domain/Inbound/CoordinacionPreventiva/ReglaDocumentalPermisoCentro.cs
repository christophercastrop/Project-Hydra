using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.CoordinacionPreventiva;

/// <summary>Selección explícita de requisitos para la revisión documental. Una revisión vacía retira la configuración.</summary>
public sealed class ReglaDocumentalPermisoCentro : EntidadConTenant
{
    public const int MaximoPorGrupo = 100;
    public Guid CentroId { get; private set; }
    public Guid ActividadId { get; private set; }
    public TipoPermisoTrabajo Tipo { get; private set; }
    public int Revision { get; private set; }
    public Guid? AnteriorId { get; private set; }
    public Guid ConfiguradaPorUsuarioId { get; private set; }
    public DateTime ConfiguradaEnUtc { get; private set; }
    private Guid[] _formacion = [];
    private Guid[] _entregaEpi = [];
    public Guid[] Formacion { get => [.. _formacion]; private set => _formacion = value; }
    public Guid[] EntregaEpi { get => [.. _entregaEpi]; private set => _entregaEpi = value; }

    private ReglaDocumentalPermisoCentro() { }

    public static ReglaDocumentalPermisoCentro Configurar(Guid centro, Guid actividad, TipoPermisoTrabajo tipo,
        ReglaDocumentalPermisoCentro? anterior, IReadOnlyCollection<Guid> formacion, IReadOnlyCollection<Guid> entregaEpi,
        Guid actor, DateTime ahoraUtc)
    {
        if (centro == Guid.Empty || actividad == Guid.Empty || !Enum.IsDefined(tipo) || actor == Guid.Empty
            || ahoraUtc.Kind != DateTimeKind.Utc || ahoraUtc == default
            || anterior is not null && (anterior.CentroId != centro || anterior.ActividadId != actividad
                || anterior.Tipo != tipo || anterior.ConfiguradaEnUtc > ahoraUtc))
            throw new ArgumentException("Revisa el Centro, la Actividad, el permiso y la revisión anterior.");

        var cursos = Ordenar(formacion);
        var entregas = Ordenar(entregaEpi);
        if (cursos.Intersect(entregas).Any())
            throw new ArgumentException("Un mismo requisito no puede acreditar formación y entrega de EPI.");
        if (anterior is null ? cursos.Length + entregas.Length == 0
            : anterior._formacion.SequenceEqual(cursos) && anterior._entregaEpi.SequenceEqual(entregas))
            throw new InvalidOperationException("La selección documental no ha cambiado.");

        return new()
        {
            CentroId = centro,
            ActividadId = actividad,
            Tipo = tipo,
            Revision = checked((anterior?.Revision ?? 0) + 1),
            AnteriorId = anterior?.Id,
            ConfiguradaPorUsuarioId = actor,
            ConfiguradaEnUtc = ahoraUtc,
            _formacion = cursos,
            _entregaEpi = entregas
        };
    }

    private static Guid[] Ordenar(IReadOnlyCollection<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count > MaximoPorGrupo || ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Count)
            throw new ArgumentException("Indica hasta 100 requisitos distintos por grupo.");
        return ids.Order().ToArray();
    }
}
