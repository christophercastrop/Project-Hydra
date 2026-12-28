using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plantillas;

namespace CaeManager.Application.Inbound.FormulariosCentro;

/// <summary>DN-24. Lista cerrada de fuentes del formulario. No se resuelven rutas ni expresiones en los Tenants.</summary>
internal enum FuenteFormularioCentro
{
    EmpresaRazonSocial, EmpresaCif, RepresentanteLegal, DocumentoRepresentanteLegal, ResponsablePrl, DocumentoResponsablePrl,
    TrabajadorNombre, TrabajadorDocumento, TrabajadorPuesto, ClienteEmpresarial, CentroNombre, CentroDireccion,
    ContratoReferencia, ContratoInicio, ContratoFin, FechaGeneracion, Constante, Manual, Firma
}

internal sealed record CampoFormularioCentro(Guid Id, FuenteFormularioCentro Fuente, TipoElementoPlantilla Tipo,
    int Pagina, double X, double Y, double Ancho, double Alto, bool Abierto = false, bool Obligatorio = false,
    string? NombreAcroForm = null, string? Constante = null)
{
    public override string ToString() => nameof(CampoFormularioCentro);
}

/// <summary>Las coordenadas de las columnas son las de la primera fila, en puntos desde la esquina superior izquierda.</summary>
internal sealed record TablaFormularioCentro(int Pagina, int FilasPorPagina, double Paso, IReadOnlyList<CampoFormularioCentro> Columnas);

/// <summary>Proyección de la versión confirmada exigida por el contrato, sin rutas del almacenamiento del Tenant TCE.</summary>
internal sealed record FormularioCentroTec(Guid TenantTecId, Guid ContratoId, Guid EmpresaId, Guid VersionId, string Idioma, EstadoConfiguracionPlantilla Estado,
    FormatoOrigenPlantilla Formato, string HuellaSha256, IReadOnlyList<CampoFormularioCentro> Campos, TablaFormularioCentro? Tabla)
{
    public override string ToString() => nameof(FormularioCentroTec);
}

/// <summary>Solo datos ya visibles del contrato y de la Empresa del Tenant TEC. La capa de lectura aporta las asignaciones confirmadas.</summary>
internal sealed record DatosFormularioTec(Guid TenantTecId, Guid ContratoId, Guid EmpresaId,
    string RazonSocial, string Cif, string ClienteEmpresarial, string CentroNombre, string? CentroDireccion,
    string? Referencia, DateOnly Inicio, DateOnly? Fin, string? RepresentanteLegal, string? DocumentoRepresentanteLegal,
    string? ResponsablePrl, string? DocumentoResponsablePrl, IReadOnlyList<AsignadoFormularioTec> Asignados)
{
    public override string ToString() => nameof(DatosFormularioTec);
}

internal sealed record AsignadoFormularioTec(Guid TenantTecId, Guid ContratoId, Guid EmpresaId, Guid TrabajadorId,
    string Nombre, string? Documento, string? Puesto)
{
    public override string ToString() => nameof(AsignadoFormularioTec);
}

internal readonly record struct CasillaFormularioTec(Guid CampoId, Guid? TrabajadorId);
internal sealed record CopiaFormularioTec(Guid VersionId, string Idioma, IReadOnlyList<Guid> Trabajadores,
    ResultadoRellenoPlantilla Relleno, IReadOnlyList<CasillaFormularioTec> ObligatoriosVacios)
{
    public override string ToString() => nameof(CopiaFormularioTec);
}

/// <summary>El original lo sube un usuario: se abre y se compone en un proceso aparte.</summary>
public interface ICompositorFormularioCentroPdf
{
    /// <summary>
    /// Compone las primeras copias de <paramref name="copias"/>, en su orden: al menos una y las que quepan en una vuelta. Las que
    /// falten se piden después. Si una no se puede componer, falla la petición entera.
    /// </summary>
    Task<Result<IReadOnlyList<ResultadoRellenoPlantilla>>> ComponerAsync(byte[] original, FormatoOrigenPlantilla formato,
        IReadOnlyList<IReadOnlyList<ElementoRellenoPlantilla>> copias, IReadOnlySet<Guid> abiertos,
        int? paginaTabla, int repeticiones, CancellationToken ct);
}
