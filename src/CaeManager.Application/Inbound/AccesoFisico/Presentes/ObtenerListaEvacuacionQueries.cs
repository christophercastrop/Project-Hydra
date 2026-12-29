using System.Globalization;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using MediatR;
using Microsoft.EntityFrameworkCore;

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
    ITenantActual tenant, IRegistroExportacionService registro, TimeProvider reloj,
    NombresParaEvacuacion empresas, IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerListaEvacuacionDelCentroQuery, ListaEvacuacionDto?>
{
    public async Task<ListaEvacuacionDto?> Handle(ObtenerListaEvacuacionDelCentroQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct))
            return null;
        return await ListaEvacuacion.GenerarAsync(request.CentroId, new ObtenerPresentesAhoraDelCentroQuery(request.CentroId),
            mediador, contratos, invalidador, usuario, actor, tenant, registro, reloj,
            (lista, actual, dentro) => empresas.EnCentroAsync(lista, actual, alcanceDatos, usuario, dentro), ct);
    }
}

public sealed class ObtenerListaEvacuacionEnPorteriaQueryHandler(
    IAutorizacionInbound autorizacion, ISender mediador, IContratosAccesoQueryContext contratos,
    IInvalidadorAlcance invalidador, ICurrentUserService usuario, IActorAuditoria actor,
    ITenantActual tenant, IRegistroExportacionService registro, TimeProvider reloj, NombresParaEvacuacion empresas)
    : IRequestHandler<ObtenerListaEvacuacionEnPorteriaQuery, ListaEvacuacionDto?>
{
    public async Task<ListaEvacuacionDto?> Handle(ObtenerListaEvacuacionEnPorteriaQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.ControlarAcceso, ct))
            return null;
        return await ListaEvacuacion.GenerarAsync(request.CentroId, new ObtenerPresentesAhoraEnPorteriaQuery(request.CentroId),
            mediador, contratos, invalidador, usuario, actor, tenant, registro, reloj,
            empresas.EnPorteriaAsync, ct);
    }
}

internal static class ListaEvacuacion
{
    internal static async Task<ListaEvacuacionDto?> GenerarAsync(Guid centroId, IRequest<PresentesAhoraDto> consulta,
        ISender mediador, IContratosAccesoQueryContext contratos, IInvalidadorAlcance invalidador, ICurrentUserService usuario,
        IActorAuditoria actor, ITenantActual tenant, IRegistroExportacionService registro, TimeProvider reloj,
        Func<PresentesAhoraDto, PresentesAhoraDto, CancellationToken, Task<Dictionary<Guid, string?>>> releerNombres, CancellationToken ct)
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
        // Una retirada de cartera o de asignación durante el registro invalida la copia, y tampoco se entrega el nombre de una
        // Empresa que la proyección actual ya oculta. Que alguien entre o salga entretanto no la invalida: la lista es la de su
        // instante, con su hora, y es la misma que se ha anotado en el registro.
        // Si ya no queda nadie de una Empresa, la proyección no la trae: su nombre se vuelve a leer de la misma fuente.
        var (vigente, nombres) = await contratos.EnInstantaneaDeLecturaAsync(async dentro =>
        {
            invalidador.Invalidar();
            var actual = await mediador.Send(consulta, dentro);
            return (actual, await releerNombres(lista, actual, dentro));
        }, ct);
        if (vigente.CentroId != centroId || vigente.Centro != lista.Centro
            || lista.Presentes.Any(p => p.EmpresaContratista is not null
                && nombres.GetValueOrDefault(p.EmpresaContratistaId) != p.EmpresaContratista)
            || tenant.TenantId != propietario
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
            .AppendLine("Solo incluye a quien tiene una entrada registrada. Puede haber más personas en el Centro.");
        // Sin entradas abiertas no se escribe un cero: un Centro que no registra accesos daría el mismo.
        if (lista.Total == 0)
            texto.AppendLine("No consta ninguna entrada abierta. Puede haber personas en el Centro y el sistema no lo sabe.");
        else
            texto.Append("Total de personas · ").AppendLine(lista.Total.ToString(CultureInfo.InvariantCulture));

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
        texto.AppendLine().Append("Fin de lista");
        if (numero > 0)
            texto.Append(" · ").Append(numero).Append(" personas");
        texto.AppendLine();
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

/// <summary>Revalida los nombres de la lista original tras registrar la exportación, incluso si ya no queda nadie de la Empresa.</summary>
public sealed class NombresParaEvacuacion(IEmpresasQueryContext empresas)
{
    internal Task<Dictionary<Guid, string?>> EnCentroAsync(PresentesAhoraDto lista, PresentesAhoraDto actual,
        IAlcanceDatosService alcanceDatos, ICurrentUserService usuario, CancellationToken ct) =>
        NombresVigentesAsync(lista, actual,
            dentro => EmpresasContratistasInbound.ParaPresentacionAsync(empresas.Empresas, alcanceDatos, usuario, dentro), ct);

    internal Task<Dictionary<Guid, string?>> EnPorteriaAsync(PresentesAhoraDto lista, PresentesAhoraDto actual, CancellationToken ct) =>
        NombresVigentesAsync(lista, actual, _ => Task.FromResult(empresas.Empresas), ct);

    private static async Task<Dictionary<Guid, string?>> NombresVigentesAsync(PresentesAhoraDto lista, PresentesAhoraDto vigente,
        Func<CancellationToken, Task<IQueryable<Empresa>>> empresasNombrables, CancellationToken ct)
    {
        var nombres = new Dictionary<Guid, string?>();
        foreach (var persona in vigente.Presentes)
            nombres[persona.EmpresaContratistaId] = persona.EmpresaContratista;

        var sinNadie = lista.Presentes
            .Where(p => p.EmpresaContratista is not null && !nombres.ContainsKey(p.EmpresaContratistaId))
            .Select(p => p.EmpresaContratistaId).Distinct().ToList();
        if (sinNadie.Count > 0)
        {
            var leidas = await (await empresasNombrables(ct)).Where(e => sinNadie.Contains(e.Id))
                .Select(e => new { e.Id, e.RazonSocial }).ToListAsync(ct);
            foreach (var empresa in leidas)
                nombres[empresa.Id] = empresa.RazonSocial;
        }
        return nombres;
    }
}
