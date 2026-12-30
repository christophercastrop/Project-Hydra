using System.Resources;
using CaeManager.Application.Contactos;
using CaeManager.Application.Documentos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Reclamaciones;

namespace CaeManager.Application.Reclamaciones;

/// <summary>
/// Lo que una reclamación enviaría, decidido sin enviar: documentos que
/// siguen siendo reclamables, destinatarios resueltos de la agenda, asunto y
/// cuerpo. Lo produce <c>PrepararAsync</c> de los handlers de envío (una sola
/// implementación) y lo consumen tanto el envío como la vista previa.
/// </summary>
/// <param name="Correos">Direcciones distintas a las que se enviaría.</param>
/// <param name="Destinatarios">Los mismos destinatarios con su nombre, una fila por dirección.</param>
/// <param name="DocumentoIds">Todos los Documentos que el envío registra como línea: los que vencen y los «Sin confirmar» sin fecha.</param>
/// <param name="Pendientes">
/// Lo pedido sin vencimiento, ya revalidado (<see cref="IPendientesDeReclamacionService"/>): los documentos que faltan y los
/// «Sin confirmar» sin fecha (estos últimos también van en <paramref name="DocumentoIds"/>). Vacío en una reclamación por vencimiento de siempre.
/// </param>
/// <param name="Extra">
/// Los destinatarios añadidos a mano (ya validados) y las direcciones en copia. Van aparte de <paramref name="Correos"/> y
/// <paramref name="Destinatarios"/>, que son solo los de la agenda: ninguno de estos se guarda en ella.
/// </param>
/// <param name="EmpresaEmpleadora">
/// Solo en una reclamación de documentos de Trabajador a la Empresa que los emplea: la Delegación a la que va (o ninguna,
/// cuando va a la agenda de la Empresa), para que la vista previa diga a dónde sale.
/// </param>
public sealed record ReclamacionPreparada(
    Guid TitularId,
    string TitularRazonSocial,
    IReadOnlyList<Guid> DocumentoIds,
    IReadOnlyList<string> Correos,
    IReadOnlyList<DestinatarioAgendaDto> Destinatarios,
    string Asunto,
    string CuerpoHtml,
    IReadOnlyList<DocumentoPendienteDto>? Pendientes = null,
    DestinatariosExtraDeReclamacion? Extra = null,
    DestinoEmpresaEmpleadoraDto? EmpresaEmpleadora = null)
{
    /// <summary>Los contactos que determinan el idioma, incluso cuando varios comparten una dirección.</summary>
    public IReadOnlyList<DestinatarioAgendaDto> ContactosDeAgenda { get; init; } = Destinatarios;
    public IdiomaPreferido Idioma { get; init; }

    private static readonly ResourceManager Textos = new(
        "CaeManager.Application.Reclamaciones.Recursos.ErroresReclamacion", typeof(ReclamacionPreparada).Assembly);

    /// <summary>La fecha y el Centro con los que viaja cada renovación. Lo que se pide sin vencimiento no lleva plazo.</summary>
    public IReadOnlyList<PlazoReclamado> Plazos { get; init; } = [];

    internal static Error ErrorIdiomaDesactualizado() => Error.Crear(
        "Reclamacion.IdiomaDesactualizado", Textos.GetString("IdiomaDesactualizado")!);

    internal static Error ErrorPlazosDesactualizados() => Error.Crear(
        "Reclamacion.PlazosDesactualizados", Textos.GetString("PlazosDesactualizados")!);

    /// <summary>
    /// Si el llamador confirma los plazos que enseñó, tienen que ser exactamente los de ahora. <c>null</c> es la vista previa, que
    /// todavía no ha enseñado ninguno.
    /// </summary>
    internal Result<ReclamacionPreparada> ValidarPlazos(IReadOnlyList<PlazoReclamado>? confirmados)
    {
        if (confirmados is not null && (confirmados.Count != Plazos.Count || !Plazos.ToHashSet().SetEquals(confirmados)))
            return Result.Fallo<ReclamacionPreparada>(ErrorPlazosDesactualizados());

        return Result.Exito(this);
    }

    /// <summary>Los correos a los que va el envío: los de la agenda más los añadidos a mano.</summary>
    public IReadOnlyList<string> CorreosParaEnviar => [.. Correos, .. (Extra ?? DestinatariosExtraDeReclamacion.Ninguno).Adicionales];

    /// <summary>Las direcciones en copia (CC).</summary>
    public IReadOnlyList<string> EnCopia => (Extra ?? DestinatariosExtraDeReclamacion.Ninguno).EnCopia;

    /// <summary>Los documentos que faltan, tal como los guarda el registro (no hay Documento al que apuntar).</summary>
    public IReadOnlyList<DocumentoQueFaltaPedido> DocumentosQueFaltan =>
        [.. (Pendientes ?? []).Where(p => p.Motivo == MotivoPendienteDeReclamacion.Ausente)
            .Select(p => new DocumentoQueFaltaPedido(p.TipoDocumentoId, p.TrabajadorId))];
}
