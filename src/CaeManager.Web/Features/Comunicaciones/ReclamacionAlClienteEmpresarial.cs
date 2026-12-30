using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacion;
using CaeManager.Application.Reclamaciones.Commands.PrepararVistaPreviaReclamacion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using MediatR;

namespace CaeManager.Web.Features.Comunicaciones;

/// <summary>Vista previa y envío de reclamaciones al Cliente empresarial desde las fichas 360.</summary>
internal static class ReclamacionAlClienteEmpresarial
{
    public static async Task<Result<(IReadOnlyList<string> Correos, IdiomaPreferido Idioma)>> RevisarCorreosAsync(
        ISender mediador, Guid clienteEmpresarialId, IReadOnlyList<Guid> documentoIds, CancellationToken cancellationToken)
    {
        var previa = await mediador.Send(new PrepararVistaPreviaReclamacionCommand(
            AmbitoAplicacion.Cliente, clienteEmpresarialId, documentoIds), cancellationToken);
        return previa.EsExitoso
            ? Result.Exito((previa.Valor.Correos, previa.Valor.Idioma))
            : Result.Fallo<(IReadOnlyList<string> Correos, IdiomaPreferido Idioma)>(previa.Error);
    }

    /// <summary>
    /// Solo una entrega parcial cambia la selección. Si falta el detalle de los fallidos, no se
    /// preselecciona ningún correo para evitar repetir una entrega ya registrada.
    /// </summary>
    public static async Task<(Result Resultado, IReadOnlyList<string>? CorreosParaReintento)> EnviarAsync(
        ISender mediador, EnviarReclamacionCommand envio)
    {
        var resultado = await mediador.Send(envio);
        IReadOnlyList<string>? reintento = resultado switch
        {
            EntregaParcialReclamacion parcial => parcial.Fallidos,
            { EsFallido: true, Error.Codigo: RegistroEnvioReclamacionService.CodigoEnvioParcial } => [],
            _ => null
        };
        return (resultado, reintento);
    }
}
