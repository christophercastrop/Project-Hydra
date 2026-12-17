using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores.Commands.CrearTrabajador;
using CaeManager.Domain.Common;
using CaeManager.Domain.Trabajadores;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.Trabajadores;

public sealed record FilaTrabajadorTec(int Fila, string? Nombre, string? Apellidos, string? Documento, string? Contratacion)
{
    public override string ToString() => $"Fila {Fila}";
}

public enum ResultadoAltaTrabajadorTec { Preparada, Creada, YaExiste, Repetida, Invalida }

public sealed record ResultadoFilaTrabajadorTec(int Fila, ResultadoAltaTrabajadorTec Resultado, string? Motivo,
    bool SeGuardaComoPasaporte = false, Guid? TrabajadorCreadoId = null);

public sealed record InformeImportacionTrabajadoresTec(IReadOnlyList<ResultadoFilaTrabajadorTec> Filas);

/// <summary>Alta local por fila. Nunca actualiza fichas ni asigna al contrato. La ejecución revalida el lote.</summary>
[AreaDelEncargo("Trabajadores")]
public sealed record ImportarTrabajadoresTecCommand(Guid EmpresaPropiaId, IReadOnlyList<FilaTrabajadorTec> Filas,
    bool Ejecutar = false) : ICommand<InformeImportacionTrabajadoresTec>
{
    public const int MaximoFilas = 1000;
}

public sealed class ImportarTrabajadoresTecCommandHandler(
    IAutorizacionInbound autorizacion, ISesionPrivilegiadaActual sesion, IActorAuditoria auditoria,
    ICurrentUserService usuario, ITenantActual tenant, IAdministradorDelTenantPropietario administrador,
    IAutorizacionEscrituraEfectiva escritura, IEmpresasQueryContext empresas, IAlcanceDatosService alcance,
    ITrabajadorRepository trabajadores, ISender emisor, PuertaAccesoDatos puerta, IInvalidadorAlcance invalidador)
    : IRequestHandler<ImportarTrabajadoresTecCommand, Result<InformeImportacionTrabajadoresTec>>
{
    public static readonly Error EmpresaNoDisponible = Error.Crear("ImportarTrabajadoresTec.Empresa",
        "No encontramos la Empresa propia para esta importación.");
    private static readonly CrearTrabajadorCommandValidator Validador = new();

    public async Task<Result<InformeImportacionTrabajadoresTec>> Handle(ImportarTrabajadoresTecCommand request,
        CancellationToken cancellationToken)
    {
        var autoridad = await AutoridadDecisionTenantTec.ComprobarAsync(
            autorizacion, sesion, auditoria, usuario, tenant, administrador, cancellationToken);
        if (autoridad.EsFallido)
            return Result.Fallo<InformeImportacionTrabajadoresTec>(autoridad.Error);
        if (tenant.TenantId is not { } propietario || propietario == Guid.Empty || request.EmpresaPropiaId == Guid.Empty)
            return Result.Fallo<InformeImportacionTrabajadoresTec>(EmpresaNoDisponible);

        using var cancelacion = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, puerta.AlCerrarse);
        var ct = cancelacion.Token;
        async Task<bool> PuedeImportarAsync()
        {
            invalidador.Invalidar();
            var actual = await AutoridadDecisionTenantTec.ComprobarAsync(
                autorizacion, sesion, auditoria, usuario, tenant, administrador, ct);
            if (actual.EsFallido || actual.Valor != autoridad.Valor || tenant.TenantId != propietario
                || await auditoria.ObtenerAsync() != ActorAuditoria.Normal(autoridad.Valor)
                || await escritura.ObtenerAutoridadCargaMasivaAsync(ct) != AutoridadCargaMasiva.Total
                || !await alcance.EmpresaParaGestionVisibleAsync(request.EmpresaPropiaId, ct))
                return false;
            var propias = await empresas.Empresas.AsNoTracking().Where(e => e.TenantId == propietario && e.EsPropia && !e.EstaEliminado)
                .Select(e => e.Id).Take(2).ToListAsync(ct);
            return propias is [var id] && id == request.EmpresaPropiaId;
        }

        if (!await PuedeImportarAsync())
            return Result.Fallo<InformeImportacionTrabajadoresTec>(EmpresaNoDisponible);
        var filas = request.Filas?.Take(ImportarTrabajadoresTecCommand.MaximoFilas + 1).ToArray();
        if (filas is null or { Length: 0 or > ImportarTrabajadoresTecCommand.MaximoFilas }
            || filas.Any(f => f is null || f.Fila < 2) || filas.Select(f => f.Fila).Distinct().Count() != filas.Length)
            return Result.Fallo<InformeImportacionTrabajadoresTec>(Error.Crear("ImportarTrabajadoresTec.Filas",
                "Revisa el número de filas y su numeración. Se admiten hasta 1000 filas de datos."));

        var informe = new List<ResultadoFilaTrabajadorTec>(filas.Length);
        var aceptadas = new Dictionary<string, int>(StringComparer.Ordinal);
        using var lote = AmbitoLoteDeSalud.Abrir();
        foreach (var fila in filas)
        {
            ct.ThrowIfCancellationRequested();
            var tipo = fila.Contratacion?.Trim().ToUpperInvariant() switch
            {
                "CUENTA AJENA" => TipoContratacion.CuentaAjena,
                "AUTÓNOMO" or "AUTONOMO" => TipoContratacion.Autonomo,
                "VOLUNTARIO" => TipoContratacion.Voluntario,
                "EXTRANJERO" => TipoContratacion.Extranjero,
                _ => (TipoContratacion?)null
            };
            var alta = new CrearTrabajadorCommand(request.EmpresaPropiaId, null, fila.Nombre?.Trim() ?? "",
                fila.Apellidos?.Trim() ?? "", fila.Documento?.Trim() ?? "", null, null, null,
                TipoContratacion: tipo ?? (TipoContratacion)(-1));
            var validacion = await Validador.ValidateAsync(alta, ct);
            var identidad = CriterioDocumentoIdentidadTrabajador.Clasificar(alta.Dni);
            if (!validacion.IsValid || identidad.Normalizado is not { } clave)
            {
                informe.Add(new(fila.Fila, ResultadoAltaTrabajadorTec.Invalida,
                    string.Join(" ", validacion.Errors.Select(e => e.PropertyName == nameof(alta.TipoContratacion)
                        ? "Elige cuenta ajena, autónomo, voluntario o extranjero." : e.ErrorMessage).Distinct())));
                continue;
            }
            if (aceptadas.TryGetValue(clave, out var primera))
            {
                informe.Add(new(fila.Fila, ResultadoAltaTrabajadorTec.Repetida, $"El documento ya figura en la fila {primera}."));
                continue;
            }
            aceptadas.Add(clave, fila.Fila);
            if (!await PuedeImportarAsync())
                return Result.Fallo<InformeImportacionTrabajadoresTec>(EmpresaNoDisponible);

            // La restricción única también incluye fichas en la Papelera. No revelar cuál de las dos coincidió.
            if ((await trabajadores.ObtenerDnisEnPapeleraAsync([clave], ct)).Contains(clave))
            {
                informe.Add(Existente(fila));
                continue;
            }
            if (!request.Ejecutar)
            {
                var existe = await trabajadores.ExisteConDniAsync(clave, cancellationToken: ct);
                informe.Add(existe ? Existente(fila) : new(fila.Fila, ResultadoAltaTrabajadorTec.Preparada, null, identidad.SeGuardaComoPasaporte));
                continue;
            }

            // Cada alta conserva su autorización y guardado. Un corte posterior no deshace altas anteriores.
            Result<Guid> resultado;
            try
            {
                resultado = await emisor.Send(alta, ct);
            }
            catch (DbUpdateException error) when (error.InnerException is DbException { SqlState: "23505" } causa
                && causa.Data["TableName"] is "Trabajadores" && causa.Data["ConstraintName"] is "IX_Trabajadores_TenantId_Dni")
            {
                // El pipeline del alta ya restauró sus cambios y auditoría. Verificar de nuevo el ámbito
                // y la identidad concreta antes de atribuir el conflicto a esta fila.
                if (!await PuedeImportarAsync())
                    return Result.Fallo<InformeImportacionTrabajadoresTec>(EmpresaNoDisponible);
                if (!await trabajadores.ExisteConDniAsync(clave, cancellationToken: ct)
                    && !(await trabajadores.ObtenerDnisEnPapeleraAsync([clave], ct)).Contains(clave))
                    throw;
                informe.Add(Existente(fila));
                continue;
            }
            if (resultado.EsExitoso)
                informe.Add(new(fila.Fila, ResultadoAltaTrabajadorTec.Creada, null, identidad.SeGuardaComoPasaporte, resultado.Valor));
            else if (resultado.Error.Codigo == "Trabajador.DniDuplicado")
                informe.Add(Existente(fila));
            else
                return Result.Fallo<InformeImportacionTrabajadoresTec>(resultado.Error);
        }

        return await PuedeImportarAsync()
            ? Result.Exito(new InformeImportacionTrabajadoresTec(informe))
            : Result.Fallo<InformeImportacionTrabajadoresTec>(EmpresaNoDisponible);
    }

    private static ResultadoFilaTrabajadorTec Existente(FilaTrabajadorTec fila) =>
        new(fila.Fila, ResultadoAltaTrabajadorTec.YaExiste, "Ya existe una ficha con ese documento de identidad.");
}
