using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.Puestos;

/// <summary>Un documento que se pide a quien ocupa el puesto. Una fila por puesto y tipo de documento, que se activa o se desactiva.</summary>
public sealed class DocumentoPuestoClienteEmpresarial : EntidadConTenant
{
    public Guid PuestoId { get; private set; }

    public Guid TipoDocumentoId { get; private set; }

    public bool Activo { get; private set; } = true;

    private DocumentoPuestoClienteEmpresarial()
    {
    }

    internal DocumentoPuestoClienteEmpresarial(Guid puestoId, Guid tipoDocumentoId)
    {
        PuestoId = puestoId;
        TipoDocumentoId = tipoDocumentoId;
    }

    internal void Activar(bool activo) => Activo = activo;
}
