using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;

namespace CaeManager.Domain.Inbound.Puestos;

/// <summary>
/// Puesto de trabajo propio de un Cliente empresarial del Tenant propietario, con los documentos que se piden al Trabajador
/// que lo ocupa. Completa el catálogo común (<see cref="PuestoCatalogo"/>), que es global y de solo lectura: no lo copia ni
/// lo modifica.
///
/// <para>
/// <b>Documentos.</b> Cambian solo por los métodos del puesto, que renuevan su versión: sus filas viven en otra tabla y, sin
/// tocar la raíz, dos ediciones simultáneas no se verían. Quitar un documento lo desactiva; no borra la fila.
/// </para>
///
/// <para>Si está habilitado se guarda aparte, en <see cref="HabilitacionPuestoClienteEmpresarial"/>.</para>
/// </summary>
public sealed class PuestoClienteEmpresarial : EntidadBase
{
    public const int LongitudMaximaNombre = ReglasCatalogoBase.LongitudMaximaNombre;
    public const int LongitudCno = 4;

    /// <summary>
    /// Código de ocupación CNO-11 a cuatro cifras. Es texto y no número: hay códigos que empiezan por cero. El mismo patrón
    /// va en el CHECK de la base.
    /// </summary>
    public const string PatronCno = "^[0-9]{4}$";

    private readonly List<DocumentoPuestoClienteEmpresarial> _documentos = [];

    /// <summary>Empresa del Tenant propietario que es su Cliente empresarial. No cambia.</summary>
    public Guid ClienteEmpresarialId { get; private set; }

    public string Nombre { get; private set; } = string.Empty;

    public string? CodigoCno { get; private set; }

    /// <summary>Todos los documentos que ha tenido el puesto, también los que ya no se piden.</summary>
    public IReadOnlyCollection<DocumentoPuestoClienteEmpresarial> Documentos => _documentos.AsReadOnly();

    private PuestoClienteEmpresarial()
    {
    }

    /// <summary>Que la Empresa sea un Cliente empresarial lo comprueba quien llama; la FK compuesta garantiza que es del mismo Tenant.</summary>
    public PuestoClienteEmpresarial(
        Guid clienteEmpresarialId, string nombre, string? codigoCno, IReadOnlyCollection<TipoDocumento> documentos)
    {
        if (clienteEmpresarialId == Guid.Empty)
            throw new ArgumentException("Elige un Cliente.");
        ClienteEmpresarialId = clienteEmpresarialId;
        Aplicar(nombre, codigoCno, documentos);
    }

    /// <summary>
    /// Deja el puesto con ese nombre, esa ocupación y exactamente esos documentos. Uno que ya se pedía se conserva aunque su
    /// tipo se haya archivado después; uno nuevo tiene que seguir en uso.
    /// </summary>
    public void Editar(string nombre, string? codigoCno, IReadOnlyCollection<TipoDocumento> documentos)
    {
        Aplicar(nombre, codigoCno, documentos);
        RenovarVersion();
    }

    /// <summary>Vacío (es opcional) o cuatro cifras.</summary>
    public static bool EsCnoValido(string? codigo) =>
        string.IsNullOrWhiteSpace(codigo) || (codigo.Trim() is { Length: LongitudCno } c && c.All(char.IsAsciiDigit));

    private void Aplicar(string nombre, string? codigoCno, IReadOnlyCollection<TipoDocumento> documentos)
    {
        ArgumentNullException.ThrowIfNull(documentos);
        var limpio = nombre?.Trim() ?? string.Empty;
        if (limpio.Length is 0 or > LongitudMaximaNombre)
            throw new ArgumentException($"El nombre del puesto es obligatorio y tiene como máximo {LongitudMaximaNombre} caracteres.");
        if (!EsCnoValido(codigoCno))
            throw new ArgumentException("El código de ocupación (CNO-11) tiene cuatro cifras.");

        // Se comprueba todo antes de cambiar nada: un documento no válido no deja el puesto a medias.
        foreach (var tipo in documentos)
        {
            if (tipo.AmbitoAplicacion != AmbitoAplicacion.Trabajador)
                throw new ArgumentException($"«{tipo.Nombre}» no es un documento de Trabajador.");
            if (tipo.Archivado && !_documentos.Any(d => d.Activo && d.TipoDocumentoId == tipo.Id))
                throw new ArgumentException($"«{tipo.Nombre}» está archivado y no se puede añadir.");
        }

        Nombre = limpio;
        CodigoCno = string.IsNullOrWhiteSpace(codigoCno) ? null : codigoCno.Trim();

        var pedidos = documentos.Select(t => t.Id).ToHashSet();
        foreach (var documento in _documentos)
            documento.Activar(pedidos.Contains(documento.TipoDocumentoId));
        foreach (var tipoId in pedidos.Where(id => _documentos.All(d => d.TipoDocumentoId != id)).ToList())
            _documentos.Add(new DocumentoPuestoClienteEmpresarial(Id, tipoId));
    }
}
