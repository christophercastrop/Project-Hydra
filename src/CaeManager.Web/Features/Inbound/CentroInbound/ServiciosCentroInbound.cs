using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;

namespace CaeManager.Web.Features.Inbound.CentroInbound;

/// <summary>El estado del Trabajador para entrar hoy en el Centro: Apto, vencido dentro de la tolerancia (puede entrar) o No apto.</summary>
public enum EstadoAptitudHoy
{
    Apto,
    EnTolerancia,
    NoApto,
}

/// <summary>
/// Una fila de «Aptos hoy». Solo lleva lo que la portería y el Gestor CAE pueden ver: el nombre del requisito que bloquea o
/// vence (por ejemplo «Certificado de aptitud») y un detalle de fechas. No existe campo para el motivo médico: la pantalla
/// no puede enseñarlo porque el modelo no lo trae (plan de pantallas Inbound, § 5 bis). Con <paramref name="ConRequisito"/> a
/// false (proyección restringida, sin <c>ValidarInbound</c>; duda 6) la fila solo lleva nombre, DNI parcial, Empresa
/// contratista y apto o no apto, y la pantalla no pinta ni el tipo de contrato ni la columna de lo que bloquea o vence.
/// <paramref name="EmpresasContratistas"/> son todas las Empresas contratistas del Trabajador en el Centro (decisión del
/// 2026-12-26: sale una sola fila, con el mejor estado de sus contratos, y el filtro por Empresa lo encuentra por cualquiera de ellas);
/// <paramref name="EmpresaContratista"/> es la que da ese estado. Nulo equivale a solo <paramref name="EmpresaContratista"/>.
/// </summary>
public sealed record TrabajadorAptoHoy(
    Guid TrabajadorId, string Nombre, string DniParcial, string EmpresaContratista, string TipoDeContrato,
    EstadoAptitudHoy Estado, string? RequisitoQueBloquea, string? Detalle, bool ConRequisito = true,
    IReadOnlyList<string>? EmpresasContratistas = null)
{
    /// <summary>Todas las Empresas por las que el filtro encuentra al Trabajador, la de la fila incluida.</summary>
    public IReadOnlyList<string> EmpresasParaFiltrar => EmpresasContratistas is { Count: > 0 } todas ? todas : [EmpresaContratista];

    // Las razones sociales pueden coincidir. El recuento por Empresa contratista usa las participaciones de la consulta.
    public IReadOnlyList<Guid> EmpresasContratistaIds { get; init; } = [];

    /// <summary>El contrato de acceso de la fila, el de <paramref name="EmpresaContratista"/>.</summary>
    public Guid ContratoAccesoId { get; init; }

    /// <summary>Solo con proyección completa: lo que no deja entrar es un requisito de su Empresa contratista.</summary>
    public bool BloqueaLaEmpresaContratista { get; init; }
}

/// <summary>
/// Puerto de la pestaña «Aptos hoy» del Centro (Q-24). Lo implementa <see cref="AptosHoyDelCentroConBackend"/>. Devuelve null
/// cuando la lectura no está disponible: la pantalla lo dice y no pinta ningún dato.
/// </summary>
public interface IAptosHoyDelCentro
{
    Task<IReadOnlyList<TrabajadorAptoHoy>?> ObtenerAsync(
        Guid centroId, CancellationToken cancellationToken = default, IReadOnlyList<ContratoAccesoFila>? contratosResueltos = null);
}
