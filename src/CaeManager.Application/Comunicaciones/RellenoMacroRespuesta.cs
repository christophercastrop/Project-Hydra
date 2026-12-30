using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Reclamaciones;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// Rellena una macro con los datos vinculados al hilo: el relleno de <c>AplicarMacroCommand</c> y de la respuesta sugerida.
/// Solo devuelve el cuerpo. Quien llama comprueba antes el alcance de la conversación y decide qué registrar.
/// Una variable sin resolver se queda tal cual, y el validador de envío la bloquea.
/// </summary>
public class RellenoMacroRespuesta(
    IComunicacionesQueryContext comunicaciones,
    IEmpresasQueryContext empresas,
    ICentrosQueryContext centros,
    ITrabajadoresQueryContext trabajadores,
    IVisitasQueryContext visitas,
    IPendientesDeReclamacionService pendientesDeReclamacion,
    IAlcanceDatosService alcanceDatos)
{
    public async Task<Result<string>> RellenarAsync(Conversacion conversacion, Guid macroId, CancellationToken cancellationToken)
    {
        var resultado = await PrepararAsync(conversacion, macroId, cancellationToken);
        return resultado.EsFallido ? Result.Fallo<string>(resultado.Error) : Result.Exito(resultado.Valor.Texto);
    }

    internal async Task<Result<(string Texto, string Huella)>> PrepararAsync(
        Conversacion conversacion, Guid macroId, CancellationToken cancellationToken)
    {
        var macro = await comunicaciones.MacrosRespuesta.AsNoTracking().FirstOrDefaultAsync(m => m.Id == macroId, cancellationToken);
        var clienteEmpresarialId = conversacion.ClienteId;
        if (macro is null || (macro.ClienteId is { } clienteEmpresarialDeMacro && clienteEmpresarialDeMacro != clienteEmpresarialId))
            return Result.Fallo<(string, string)>(Error.Crear("Macro.NoEncontrada", "No encontramos esta plantilla para la conversación."));

        if (clienteEmpresarialId is { } clienteEmpresarial &&
            !await alcanceDatos.ClienteVisibleAsync(clienteEmpresarial, cancellationToken))
            return Result.Fallo<(string, string)>(Error.Crear("Macro.NoEncontrada", "No encontramos esta plantilla para la conversación."));

        var participantes = await comunicaciones.ParticipantesConversacion.AsNoTracking()
            .Where(p => p.ConversacionId == conversacion.Id).ToListAsync(cancellationToken);
        Guid? EntidadUnica(TipoParticipanteOrigen tipo)
        {
            var ids = participantes.Where(p => p.TipoOrigen == tipo && p.EntidadRelacionadaId != null)
                .Select(p => p.EntidadRelacionadaId!.Value).Distinct().ToList();
            return ids.Count == 1 ? ids[0] : null;
        }

        var empresaId = conversacion.EmpresaId ?? EntidadUnica(TipoParticipanteOrigen.Empresa);
        var trabajadorId = EntidadUnica(TipoParticipanteOrigen.Trabajador);
        var centroId = EntidadUnica(TipoParticipanteOrigen.Centro);
        if (empresaId is { } empresa && !await alcanceDatos.EmpresaParaGestionVisibleAsync(empresa, cancellationToken)) empresaId = null;
        if (trabajadorId is { } trabajador && !await alcanceDatos.TrabajadorVisibleAsync(trabajador, cancellationToken)) trabajadorId = null;
        var visitaIds = comunicaciones.EventosConversacion
            .Where(e => e.ConversacionId == conversacion.Id && e.Tipo == TipoEventoConversacion.VisitaCreada)
            .Select(e => e.ReferenciaId);
        var visitasDelHilo = await visitas.Visitas.Where(v => visitaIds.Contains(v.Id))
            .Select(v => new { v.Id, v.CentroId, v.FechaInicio, v.FechaFin }).ToListAsync(cancellationToken);
        if (centroId is null && visitasDelHilo.Select(v => v.CentroId).Distinct().Count() == 1)
            centroId = visitasDelHilo[0].CentroId;
        if (centroId is { } centro && !await alcanceDatos.CentroVisibleAsync(centro, cancellationToken)) centroId = null;

        // Regla documental única (vencidos, ausentes y sin confirmar, solo documentos operativos).
        // Los pendientes de Trabajador solo con un Trabajador inequívoco: sin él, un Centro
        // traería los de Trabajadores de otras Empresas.
        var nombresPendientes = new List<string>();
        var fuentes = new List<string>();
        void Registrar(IEnumerable<PendientesDeUnTitular> grupos)
        {
            foreach (var grupo in grupos)
                foreach (var pendiente in grupo.Pendientes)
                {
                    nombresPendientes.Add(pendiente.TipoDocumentoNombre);
                    fuentes.Add($"{grupo.TitularId}:{pendiente.Clave}:{pendiente.TipoDocumentoId}");
                }
        }
        if (clienteEmpresarialId is { } empresaDestinatariaId && trabajadorId is { } id)
        {
            var pendientes = await pendientesDeReclamacion.ListarParaClientesAsync(
                centroId, empresaDestinatariaId, new[] { id }, null, cancellationToken);
            Registrar(pendientes);
        }
        if (empresaId != null)
        {
            var pendientes = await pendientesDeReclamacion.ListarParaEmpresasAsync(empresaId, null, cancellationToken);
            Registrar(pendientes);
        }

        // Solo datos vinculados al hilo. Varias visitas o participantes no se eligen al azar.
        var visita = visitasDelHilo.Count == 1 && visitasDelHilo[0].CentroId == centroId ? visitasDelHilo[0] : null;
        var valores = new Dictionary<string, string?>
        {
            ["Empresa"] = await empresas.Empresas.Where(e => e.Id == empresaId).Select(e => e.RazonSocial).FirstOrDefaultAsync(cancellationToken),
            ["CIF de la Empresa"] = await empresas.Empresas.Where(e => e.Id == empresaId).Select(e => e.Cif).FirstOrDefaultAsync(cancellationToken),
            ["Cliente empresarial"] = await empresas.Empresas.Where(e => e.Id == clienteEmpresarialId).Select(e => e.RazonSocial).FirstOrDefaultAsync(cancellationToken),
            ["Centro"] = await centros.Centros.Where(c => c.Id == centroId).Select(c => c.Nombre).FirstOrDefaultAsync(cancellationToken),
            ["Trabajador"] = await trabajadores.Trabajadores.Where(t => t.Id == trabajadorId).Select(t => t.Nombre + " " + t.Apellidos).FirstOrDefaultAsync(cancellationToken),
            ["fecha de la visita"] = visita?.FechaInicio.ToString("dd/MM/yyyy"),
            ["fin de la visita"] = visita?.FechaFin.ToString("dd/MM/yyyy"),
            ["documentos pendientes"] = nombresPendientes.Count > 0 ? string.Join(", ", nombresPendientes.Distinct().Order()) : null
        };

        // Dos fuentes pueden mostrar el mismo nombre. Reproducir el texto por sí solo no prueba su identidad.
        var identidad = $"{macro.Id}:{clienteEmpresarialId}:{empresaId}:{trabajadorId}:{centroId}:{visita?.Id}:"
            + string.Join("|", fuentes.Order(StringComparer.Ordinal));
        var huella = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identidad)));
        return Result.Exito((VariablesPlantillaRespuesta.Rellenar(macro.CuerpoHtml, valores), huella));
    }
}
