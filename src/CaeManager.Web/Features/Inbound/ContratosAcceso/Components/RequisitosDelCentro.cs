using CaeManager.Application.Inbound.ContratosAcceso.Commands.CrearContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerTiposDocumentoParaIncluir;
using CaeManager.Application.Inbound.ContratosAcceso.QueSeLePedira;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.Requisitos;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Components;

/// <summary>
/// Lo que se pide en un Centro del alta y los cambios que se hacen solo para este contrato. Cada tipo de documento lleva un solo
/// cambio (<see cref="RequisitosDelAlta"/>): dejar de exigirlo sustituye a hacerlo obligatorio o no.
/// </summary>
public sealed class RequisitosDelCentro(Guid centroId, string nombre)
{
    private readonly Dictionary<Guid, RequisitoNoExigidoEnElAlta> _noExigidos = [];
    private readonly Dictionary<Guid, bool> _obligatorios = [];
    private readonly List<RequisitoAnadido> _anadidos = [];
    private IReadOnlyList<TipoDocumentoParaIncluirDto> _tipos = [];

    public Guid CentroId { get; } = centroId;
    public string Nombre { get; } = nombre;

    /// <summary>Nulo si no se pudo leer.</summary>
    public QueSeLePediraInboundDto? Pedidos { get; private set; }

    public IReadOnlyList<RequisitoAnadido> Anadidos => _anadidos;
    public bool HayCambios => _noExigidos.Count > 0 || _obligatorios.Count > 0 || _anadidos.Count > 0;

    private IEnumerable<RequisitoQueSePideDto> Todos => Pedidos is { } p ? p.EmpresaContratista.Concat(p.Trabajadores) : [];

    public int Exigidos => Todos.Count(r => !_noExigidos.ContainsKey(r.TipoDocumentoId)) + _anadidos.Count;

    // Los requisitos por puesto no acreditan la entrada. Un requisito no bloqueante sí permite aportar el documento.
    public bool SinDocumentosDeTrabajador => Pedidos is { } pedidos
        && !pedidos.Trabajadores.Any(r => !_noExigidos.ContainsKey(r.TipoDocumentoId)
            && (r.Niveles.Count == 0 || r.Niveles.Any(n => n.Capa != TipoPlantillaRequisitos.PorPuesto)))
        && !_anadidos.Any(a => _tipos.Any(t => t.Id == a.Id && t.AmbitoAplicacion == AmbitoAplicacion.Trabajador));

    public bool PuedeAnadirDocumentoDeTrabajador => TiposDisponibles.Any(t => t.AmbitoAplicacion == AmbitoAplicacion.Trabajador);

    /// <summary>Los documentos que se pueden añadir: los que este contrato todavía no pide.</summary>
    public IReadOnlyList<TipoDocumentoParaIncluirDto> TiposDisponibles =>
        [.. _tipos.Where(t => Todos.All(r => r.TipoDocumentoId != t.Id) && _anadidos.All(a => a.Id != t.Id))];

    public void Cargar(QueSeLePediraInboundDto pedidos, IReadOnlyList<TipoDocumentoParaIncluirDto> tipos)
    {
        Pedidos = pedidos;
        _tipos = tipos;
    }

    /// <summary>Lo exige la ley si algún nivel es N1: el servidor no deja quitarlo ni dejar de bloquear el acceso.</summary>
    public static bool LoExigeLaLey(RequisitoQueSePideDto requisito) =>
        requisito.NivelOrigen == NivelExigencia.N1 || requisito.Niveles.Any(n => n.NivelOrigen == NivelExigencia.N1);

    public RequisitoNoExigidoEnElAlta? NoExigido(Guid tipoId) => _noExigidos.GetValueOrDefault(tipoId);

    public bool EsObligatorio(RequisitoQueSePideDto requisito) =>
        _obligatorios.TryGetValue(requisito.TipoDocumentoId, out var valor) ? valor : Configurado(requisito);

    public void DejarDeExigir(RequisitoNoExigidoEnElAlta cambio)
    {
        _obligatorios.Remove(cambio.TipoDocumentoId);
        _noExigidos[cambio.TipoDocumentoId] = cambio;
    }

    public void VolverAExigir(Guid tipoId) => _noExigidos.Remove(tipoId);

    public void CambiarObligatorio(RequisitoQueSePideDto requisito, bool obligatorio)
    {
        if (obligatorio == Configurado(requisito))
            _obligatorios.Remove(requisito.TipoDocumentoId);
        else
            _obligatorios[requisito.TipoDocumentoId] = obligatorio;
    }

    public void Anadir(Guid tipoId)
    {
        if (TiposDisponibles.FirstOrDefault(t => t.Id == tipoId) is { } tipo)
            _anadidos.Add(new RequisitoAnadido(tipo.Id, tipo.Nombre));
    }

    public void Quitar(Guid tipoId) => _anadidos.RemoveAll(a => a.Id == tipoId);

    public RequisitosDelAlta AComando() => new()
    {
        NoExigidos = [.. _noExigidos.Values],
        Cambiados = [.. _obligatorios.Select(c => new ObligatoriedadEnElAlta(c.Key, c.Value))],
        Anadidos = [.. _anadidos.Select(a => new RequisitoAnadidoEnElAlta(a.Id, a.Obligatorio))],
    };

    private static bool Configurado(RequisitoQueSePideDto requisito) => requisito.Efecto.HasFlag(EfectoRequisito.BloqueaAcceso);
}

/// <summary>Un documento añadido solo a este contrato. Nace obligatorio.</summary>
public sealed class RequisitoAnadido(Guid id, string nombre)
{
    public Guid Id { get; } = id;
    public string Nombre { get; } = nombre;
    public bool Obligatorio { get; set; } = true;
}