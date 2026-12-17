using System.Globalization;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using MediatR;

namespace CaeManager.Application.Inbound.AccesoFisico.Presentes;

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerListaEvacuacionDelCentroQuery(Guid CentroId) : IRequest<ListaEvacuacionDto?>;

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerListaEvacuacionEnPorteriaQuery(Guid CentroId) : IRequest<ListaEvacuacionDto?>;

/// <summary>Copia autónoma para imprimir o consultar sin conexión. No acredita la aptitud de entrada.</summary>
public sealed record ListaEvacuacionDto(DateTime ConsultaUtc, int Total, byte[] Contenido)
{
    public string NombreArchivo => FormattableString.Invariant($"evacuacion-{ConsultaUtc:yyyyMMdd-HHmmss}Z.txt");
    public string TipoMime => "text/plain; charset=utf-8";
}

public sealed class ObtenerListaEvacuacionDelCentroQueryHandler(
    IAutorizacionInbound autorizacion, ISender mediador, IContratosAccesoQueryContext contratos,
    IInvalidadorAlcance invalidador, ICurrentUserService usuario, IActorAuditoria actor,
    ITenantActual tenant, IRegistroExportacionService registro, TimeProvider reloj)
    : IRequestHandler<ObtenerListaEvacuacionDelCentroQuery, ListaEvacuacionDto?>
{
    public async Task<ListaEvacuacionDto?> Handle(ObtenerListaEvacuacionDelCentroQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct))
            return null;
        return await ListaEvacuacion.GenerarAsync(request.CentroId, new ObtenerPresentesAhoraDelCentroQuery(request.CentroId),
            mediador, contratos, invalidador, usuario, actor, tenant, registro, reloj, ct);
    }
}

public sealed class ObtenerListaEvacuacionEnPorteriaQueryHandler(
    IAutorizacionInbound autorizacion, ISender mediador, IContratosAccesoQueryContext contratos,
    IInvalidadorAlcance invalidador, ICurrentUserService usuario, IActorAuditoria actor,
    ITenantActual tenant, IRegistroExportacionService registro, TimeProvider reloj)
    : IRequestHandler<ObtenerListaEvacuacionEnPorteriaQuery, ListaEvacuacionDto?>
{
    public async Task<ListaEvacuacionDto?> Handle(ObtenerListaEvacuacionEnPorteriaQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.ControlarAcceso, ct))
            return null;
        return await ListaEvacuacion.GenerarAsync(request.CentroId, new ObtenerPresentesAhoraEnPorteriaQuery(request.CentroId),
            mediador, contratos, invalidador, usuario, actor, tenant, registro, reloj, ct);
    }
}

internal static class ListaEvacuacion
{
    internal static async Task<ListaEvacuacionDto?> GenerarAsync(Guid centroId, IRequest<PresentesAhoraDto> consulta,
        ISender mediador, IContratosAccesoQueryContext contratos, IInvalidadorAlcance invalidador, ICurrentUserService usuario,
        IActorAuditoria actor, ITenantActual tenant, IRegistroExportacionService registro, TimeProvider reloj, CancellationToken ct)
    {
        if (centroId == Guid.Empty || contratos.HayTransaccionAbierta || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } id || id == Guid.Empty)
            return null;
        var identidad = await actor.ObtenerAsync();
        if (identidad.ResolverTipoActor() != TipoActor.Persona || identidad.ActorRealUsuarioId != id
            || identidad.UsuarioSimuladoId.HasValue || identidad.Via is TipoViaAcceso.SesionPrivilegiada or TipoViaAcceso.Desconocida)
            return null;

        // La consulta original decide la cartera o asignación y qué Empresas se pueden nombrar.
        // Un reintento de la lectura tampoco debe duplicar el registro de la exportación.
        Task<(DateTimeOffset, PresentesAhoraDto)> LeerAsync() => contratos.EnInstantaneaDeLecturaAsync(async dentro =>
        {
            invalidador.Invalidar();
            return (reloj.GetUtcNow(), await mediador.Send(consulta, dentro));
        }, ct);
        var (instante, lista) = await LeerAsync();
        if (lista.CentroId != centroId || string.IsNullOrWhiteSpace(lista.Centro) || lista.Total != lista.Presentes.Count)
            return null;

        var contenido = Componer(lista, instante);
        if (contratos.HayTransaccionAbierta || tenant.TenantId != propietario
            || await usuario.ObtenerUsuarioActualIdAsync() != id || await actor.ObtenerAsync() != identidad)
            return null;
        await registro.RegistrarAsync(nameof(RegistroAcceso), lista.Total, new Dictionary<string, string>
        {
            ["finalidad"] = "evacuacion",
            ["centroId"] = centroId.ToString("D"),
            ["formato"] = "txt",
            ["origen"] = consulta is ObtenerPresentesAhoraEnPorteriaQuery ? "porteria" : "centro",
            ["consultaUtc"] = instante.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)
        }, ct);
        // Una retirada de cartera o de asignación durante el registro invalida la copia. Tampoco
        // entregar nombres que la proyección actual ya no muestra. La traza es de generación.
        var (_, vigente) = await LeerAsync();
        if (vigente.CentroId != centroId || vigente.Centro != lista.Centro
            || !vigente.Presentes.SequenceEqual(lista.Presentes) || tenant.TenantId != propietario
            || await usuario.ObtenerUsuarioActualIdAsync() != id || await actor.ObtenerAsync() != identidad)
            return null;
        return new(instante.UtcDateTime, lista.Total, contenido);
    }

    private static byte[] Componer(PresentesAhoraDto lista, DateTimeOffset instante)
    {
        static string Hora(DateTimeOffset fecha) => TimeZoneInfo.ConvertTime(fecha, DiaDeNegocio.Zona)
            .ToString("dd/MM/yyyy HH:mm:ss zzz", CultureInfo.InvariantCulture);

        var texto = new StringBuilder()
            .AppendLine("EVACUACIÓN · Personas presentes según el registro de accesos")
            .Append("Centro de Trabajo · ").AppendLine(UnaLinea(lista.Centro!))
            .Append("Consulta iniciada · ").AppendLine(Hora(instante))
            .AppendLine("Copia sin actualización automática. No autoriza entradas.")
            .Append("Total de personas · ").AppendLine(lista.Total.ToString(CultureInfo.InvariantCulture));

        var numero = 0;
        foreach (var grupo in lista.Presentes.GroupBy(p => p.EmpresaContratistaId))
        {
            var nombre = grupo.First().EmpresaContratista;
            texto.AppendLine().Append("Empresa contratista · ")
                .Append(string.IsNullOrWhiteSpace(nombre) ? "Empresa no disponible" : UnaLinea(nombre))
                .Append(" · ").AppendLine(grupo.Count().ToString(CultureInfo.InvariantCulture));
            foreach (var persona in grupo)
            {
                texto.Append("[ ] ").Append(++numero).Append(". ").Append(UnaLinea(persona.Trabajador))
                    .Append(" · Entrada ").AppendLine(Hora(new DateTimeOffset(persona.EntradaUtc, TimeSpan.Zero)));
            }
        }
        texto.AppendLine().Append("Fin de lista · ").Append(numero).AppendLine(" personas");
        return Encoding.UTF8.GetBytes(texto.ToString());
    }

    private static string UnaLinea(string valor)
    {
        var resultado = new StringBuilder(valor.Length);
        foreach (var caracter in valor.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(caracter) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                resultado.Append(' ');
            else
                resultado.Append(caracter);
        }
        return resultado.ToString().Trim();
    }
}
