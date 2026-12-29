using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// La plantilla de un Centro del Tenant TCE con los tipos de documento que pide, para las pruebas que leen o validan Documentos
/// de la Empresa contratista y cuyo objeto no son los requisitos. Los requisitos sembrados no bloquean el acceso y no fijan
/// vigencia: no cambian la aptitud de nadie. Se puede llamar dos veces con los mismos tipos.
/// </summary>
internal static class PedidosDelCentroDePrueba
{
    public sealed record Tipo(string Nombre, AmbitoAplicacion Ambito, SensibilidadDocumental Sensibilidad);

    public static readonly Tipo Formacion = new("Formación PRL", AmbitoAplicacion.Trabajador, SensibilidadDocumental.DatosPersonales);

    public static readonly Tipo Seguro =
        new("Seguro de responsabilidad civil", AmbitoAplicacion.Empresa, SensibilidadDocumental.SinDatosPersonales);

    /// <summary>El Tenant TCE tiene que tener ya el tipo, con su marca «solo conclusión de aptitud»: aquí no se crea marcado.</summary>
    public static readonly Tipo CertificadoAptitud =
        new(TipoDocumento.NombreCertificadoAptitud, AmbitoAplicacion.Trabajador, SensibilidadDocumental.CategoriaEspecialSalud);

    public static readonly AtributosRequisito SinBloquear = new(OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento,
        null, null, false, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);

    /// <summary>
    /// Pide esos tipos en la plantilla activa del Centro, que crea si no la hay, y guarda. Reutiliza el tipo propio del Tenant
    /// TCE con ese nombre y ámbito y, si falta, lo crea.
    /// </summary>
    public static async Task PedirAsync(CaeManagerDbContext tce, Guid centroId, params Tipo[] pedidos)
    {
        var plantilla = await tce.PlantillasRequisitos.Include(p => p.Requisitos)
            .SingleOrDefaultAsync(p => p.CentroId == centroId && p.Activa);
        if (plantilla is null)
        {
            plantilla = PlantillaRequisitos.ParaCentro(centroId);
            tce.PlantillasRequisitos.Add(plantilla);
        }

        foreach (var pedido in pedidos)
        {
            var tipo = await tce.TiposDocumento
                .SingleOrDefaultAsync(t => t.Nombre == pedido.Nombre && t.AmbitoAplicacion == pedido.Ambito && !t.Archivado);
            if (tipo is null)
            {
                tipo = new TipoDocumento(pedido.Nombre, null, false, 1, pedido.Ambito, sensibilidad: pedido.Sensibilidad);
                tce.TiposDocumento.Add(tipo);
            }

            if (plantilla.Requisitos.All(r => r.TipoDocumentoId != tipo.Id))
                plantilla.AnadirRequisito(tipo, requisitoBase: null, SinBloquear);
        }

        await tce.SaveChangesAsync();
    }

    /// <summary>Retira la plantilla activa del Centro y guarda, para la prueba que necesita la suya: solo cabe una activa.</summary>
    public static async Task RetirarAsync(CaeManagerDbContext tce, Guid centroId)
    {
        var plantilla = await tce.PlantillasRequisitos.SingleAsync(p => p.CentroId == centroId && p.Activa);
        plantilla.Retirar();
        await tce.SaveChangesAsync();
    }

    /// <summary>
    /// Borra la plantilla activa del Centro como si no hubiera existido, con la identidad propietaria: la retirada sigue contando
    /// para la aptitud, y hay pruebas que fijan ellas qué se pidió alguna vez.
    /// </summary>
    public static async Task BorrarAsync(CaeManagerDbContext propietario, Guid centroId)
    {
        var id = await propietario.PlantillasRequisitos.Where(p => p.CentroId == centroId && p.Activa).Select(p => p.Id).SingleAsync();
        await propietario.Set<RequisitoPlantilla>().Where(r => r.PlantillaId == id).ExecuteDeleteAsync();
        await propietario.PlantillasRequisitos.Where(p => p.Id == id).ExecuteDeleteAsync();
    }
}
