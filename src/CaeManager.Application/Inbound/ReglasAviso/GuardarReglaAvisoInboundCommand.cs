using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ReglasAviso;

public enum AccionReglaAviso
{
    Crear,
    Editar,
    Pausar,
    Reanudar,
    Retirar,
}

[AreaDelEncargo("ContratosAcceso")]
public sealed record GuardarReglaAvisoInboundCommand(
    AccionReglaAviso Accion, ReferenciaReglaAviso? Referencia, AjustesReglaAviso? Ajustes = null) : ICommand, IComandoInbound;

public static class ErroresReglaAviso
{
    public static readonly Error Invalida = Error.Crear("ReglaAviso.Invalida", "Revisa los datos de la regla de aviso.");
    public static readonly Error Empresa = Error.Crear("ReglaAviso.Empresa", "La Empresa contratista aún no está disponible como destinataria.");
    public static readonly Error Ocultos = Error.Crear("ReglaAviso.Ocultos",
        "Necesitas ver todos los Centros de Trabajo a los que se aplica la regla.");
    public static readonly Error Nombre = Error.Crear("ReglaAviso.Nombre",
        "El nombre de la regla es obligatorio y admite hasta 200 caracteres sin caracteres de control.");
    public static readonly Error Seleccion = Error.Crear("ReglaAviso.Seleccion", "Selecciona al menos un Centro de Trabajo de tu cartera.");
}

public sealed class GuardarReglaAvisoInboundCommandHandler(
    IAutorizacionInbound autorizacionInbound, ISender mediador, IAlcanceDatosService alcanceDatos,
    IReglasAvisoInboundRepository repositorio, IUnitOfWork unidad, IDescarteCambiosPendientes descarte, TimeProvider reloj)
    : IRequestHandler<GuardarReglaAvisoInboundCommand, Result>
{
    public async Task<Result> Handle(GuardarReglaAvisoInboundCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);
        if (!await mediador.Send(new LineaInboundVigenteQuery(), cancellationToken))
            return Result.Fallo(ConfiguracionInboundErrores.SinLineaInbound);

        var cartera = await CarteraReglasAviso.ObtenerAsync(alcanceDatos, repositorio, cancellationToken);
        if (cartera is null)
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        var hoy = DiaDeNegocio.Hoy(reloj);
        ReglaAvisoTenantInbound? regla = null;
        switch (request.Referencia)
        {
            case null when request.Accion == AccionReglaAviso.Crear:
                break;
            case { Id: null, SerieInicial: { } nombre, Revision: 0 }:
                regla = ReglaAvisoTenantInbound.DeSerieIniciales(hoy).SingleOrDefault(r => r.Nombre == nombre);
                if (regla is null)
                    return Result.Fallo(ErroresReglaAviso.Invalida);
                if (await repositorio.Reglas.AnyAsync(r => r.DeSerie && r.Nombre == nombre, cancellationToken))
                    return Result.Fallo(ConfiguracionInboundErrores.Conflicto);
                break;
            case { Id: { } id, SerieInicial: null, Revision: > 0 } referencia:
                regla = await repositorio.ObtenerParaEditarAsync(id, cancellationToken);
                if (regla is null || !cartera.Incluye(regla) || regla.Revision != referencia.Revision)
                    return Result.Fallo(ConfiguracionInboundErrores.Conflicto);
                break;
            default:
                return Result.Fallo(ErroresReglaAviso.Invalida);
        }

        if (regla is not null && cartera.SoloLectura(regla))
            return Result.Fallo(ErroresReglaAviso.Ocultos);

        var revision = regla?.Revision;
        try
        {
            if (request.Ajustes is { } datos)
            {
                if (datos.ParaEmpresa)
                    return Result.Fallo(ErroresReglaAviso.Empresa);
                if (request.Accion != (regla is null ? AccionReglaAviso.Crear : AccionReglaAviso.Editar)
                    || datos.DeSerie != (regla?.DeSerie ?? false) || datos.Centros is null || datos.Estados is null)
                    return Result.Fallo(ErroresReglaAviso.Invalida);

                if (!ReglaAvisoInbound.EsNombreValido(datos.Nombre))
                    return Result.Fallo(ErroresReglaAviso.Nombre);

                if (datos.TodosLosCentros && !cartera.VeTodos)
                    return Result.Fallo(ErroresReglaAviso.Ocultos);
                if (datos.TodosLosCentros && datos.Centros.Count != 0)
                    return Result.Fallo(ErroresReglaAviso.Invalida);
                if (!datos.TodosLosCentros && (datos.Centros.Count == 0 || datos.Centros.Any(id => !cartera.Ids.Contains(id))))
                    return Result.Fallo(ErroresReglaAviso.Seleccion);

                var pauta = Pauta(datos, regla, hoy);
                if (regla is null)
                    regla = ReglaAvisoTenantInbound.Propia(datos.Nombre, pauta, hoy, datos.TodosLosCentros, datos.Centros, cartera.Ids);
                else
                {
                    regla.Editar(datos.Nombre, pauta, hoy);
                    regla.EditarCentrosVisibles(datos.TodosLosCentros, datos.Centros, cartera.Ids, hoy, cartera.VeTodos);
                }
                regla.EditarMensaje(datos.PorCorreo, datos.AlIniciarSesion, datos.Asunto, datos.Cuerpo);
            }
            else if (regla is not null && request.Accion is AccionReglaAviso.Pausar or AccionReglaAviso.Reanudar)
                regla.CambiarEstado(request.Accion == AccionReglaAviso.Reanudar, hoy);
            else if (regla is { DeSerie: false } && request.Accion == AccionReglaAviso.Retirar)
                regla.Retirar();
            else
                return Result.Fallo(ErroresReglaAviso.Invalida);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            descarte.DescartarCambiosPendientes();
            return Result.Fallo(ErroresReglaAviso.Invalida);
        }

        if (request.Referencia?.Id is not null && regla.Revision == revision)
            return Result.Exito();

        if (request.Referencia?.Id is null)
            repositorio.Agregar(regla);

        try
        {
            await unidad.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || ex.InnerException is DbException { SqlState: "23505" })
        {
            descarte.DescartarCambiosPendientes();
            return Result.Fallo(ConfiguracionInboundErrores.Conflicto);
        }
        catch
        {
            descarte.DescartarCambiosPendientes();
            throw;
        }

        return Result.Exito();
    }

    private static PautaAvisoInbound Pauta(AjustesReglaAviso datos, ReglaAvisoTenantInbound? regla, DateOnly hoy) =>
        datos.Disparador switch
        {
            DisparadorAvisoInbound.Vencimiento => PautaAvisoInbound.Vencimiento(datos.DiasUmbral, datos.RepetirCadaDias),
            DisparadorAvisoInbound.EstadoDelRequerimiento when regla is { DeSerie: true } && datos.RepetirCadaDias == 0
                && datos.Estados.ToHashSet().SetEquals([EstadoParaAvisoInbound.Rechazado, EstadoParaAvisoInbound.Incompleto]) =>
                ReglaAvisoInbound.RechazoDeSerie(regla.Id, hoy).Pauta,
            DisparadorAvisoInbound.EstadoDelRequerimiento => PautaAvisoInbound.PorEstado(datos.RepetirCadaDias, [.. datos.Estados]),
            DisparadorAvisoInbound.DocumentoNuevo => PautaAvisoInbound.DocumentoNuevo(),
            DisparadorAvisoInbound.ResumenPeriodico when datos.DiaResumen is { } dia => PautaAvisoInbound.ResumenSemanal(dia),
            _ => throw new ArgumentException(nameof(datos)),
        };
}
