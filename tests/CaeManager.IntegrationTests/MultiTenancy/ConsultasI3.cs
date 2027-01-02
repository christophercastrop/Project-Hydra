using CaeManager.Application.Asignaciones.Commands.CrearAsignacion;
using CaeManager.Application.Asignaciones.Commands.DarDeBajaAsignacion;
using CaeManager.Application.Centros.Commands.CrearCentro;
using CaeManager.Application.Centros.Commands.EditarCentro;
using CaeManager.Application.Centros.Commands.EliminarCentro;
using CaeManager.Application.Centros.Commands.EstablecerGestionCaeCentro;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.CrearMacro;
using CaeManager.Application.Comunicaciones.Commands.EditarMacro;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Documentos.Commands.MarcarAcreditacionAceptada;
using CaeManager.Application.Documentos.Commands.MarcarAcreditacionRechazada;
using CaeManager.Application.Documentos.Queries.PrepararEntregaArchivoExtension;
using CaeManager.Application.Gestiones.Commands.CompletarGestion;
using CaeManager.Application.Gestiones.Commands.EliminarGestion;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Application.Incidencias.Commands.CrearIncidencia;
using CaeManager.Application.Incidencias.Commands.EliminarIncidencia;
using CaeManager.Application.Incidencias.Commands.MarcarResueltaIncidencia;
using CaeManager.Application.Plantillas.Queries.ObtenerPlantillaDocumentoVersion;
using CaeManager.Application.Reportes.Queries;
using CaeManager.Application.Retencion.Queries;
using CaeManager.Application.Subcontratas.Commands.CrearSubcontrata;
using CaeManager.Application.Subcontratas.Commands.EliminarSubcontrata;
using CaeManager.Application.Tenants.Queries.ObtenerLogoOrganizacion;
using CaeManager.Application.Visitas.Commands.CancelarVisita;
using CaeManager.Application.Visitas.Commands.MarcarNotificadoCliente;
using CaeManager.Application.Visitas.Queries.ObtenerPaqueteDocumentalVisita;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Gestiones;
using CaeManager.Domain.Incidencias;
using CaeManager.Domain.Plantillas;
using CaeManager.Domain.Retencion;
using CaeManager.Domain.Visitas;
using CaeManager.Infrastructure.Persistence.Seed;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PdfSharp.Pdf;

namespace CaeManager.IntegrationTests.MultiTenancy;

internal sealed class ConsultasI3(EscalaYAislamientoFixture datos, LadoOperadorCae propio, LadoOperadorCae otro)
{
    private const string A = CatalogoPilotoOutbound.NombreTenantA;
    private const string C = CatalogoPilotoOutbound.NombreTenantC;
    private const string D = CatalogoPilotoOutbound.NombreTenantD;
    private readonly HashSet<Type> _verificadas = [];

    private Task<T> EnviarAsync<T>(LadoOperadorCae lado, string nombre, IRequest<T> peticion) =>
        datos.ComoGestorEnAsync(lado, nombre, sp => sp.GetRequiredService<ISender>().Send(peticion));

    private Task<T> EnBaseAsync<T>(string nombre, Func<CaeManagerDbContext, Task<T>> accion) =>
        datos.ComoGestorEnAsync(propio, nombre, sp => accion(sp.GetRequiredService<CaeManagerDbContext>()));

    private static void Rechazo(Result respuesta, string codigo)
    {
        respuesta.EsFallido.Should().BeTrue();
        respuesta.Error.Codigo.Should().Be(codigo);
    }

    internal async Task<HashSet<Type>> EjecutarAsync()
    {
        var logo = new ObtenerLogoOrganizacionQuery();
        var propioDto = await EnviarAsync(propio, D, logo);
        var ajenoDto = await EnviarAsync(otro, D, logo);
        propioDto!.TenantId.Should().Be(propio.Tenants[D]);
        ajenoDto!.TenantId.Should().Be(otro.Tenants[D]);
        ajenoDto.Nombre.Should().NotBe(propioDto.Nombre);
        _verificadas.Add(logo.GetType());

        var centro = datos.FichaDe(propio, D).Centro!.Value;
        var informe = new GenerarInformeAsignacionesQuery(null, centro);
        (await EnviarAsync(otro, D, informe)).Should().BeNull();
        var filas = await EnviarAsync(propio, D, informe);
        filas!.Filas.Should().NotBeEmpty();
        var nombre = await EnBaseAsync(D, db => db.Centros.Where(c => c.Id == centro).Select(c => c.Nombre).SingleAsync());
        filas.Filas.Should().OnlyContain(f => f.CentroNombre == nombre);
        _verificadas.Add(informe.GetType());

        await ExportacionAsync();
        await PlantillaYPurgaAsync();
        await HerramientasAsync();
        await VisitaAsync();
        await AcreditacionAsync();
        await IdentificadoresAsync();
        return _verificadas;
    }

    // Aquí ambos Gestores CAE conservan un rol de escritura en su propio contexto. Lo que cambia
    // es la pertenencia de las claves. Cada relectura abre un ámbito distinto al de la orden.
    private async Task IdentificadoresAsync()
    {
        var ficha = datos.FichaDe(propio, D);
        var contraparte = datos.FichaDe(otro, D);
        var clienteEmpresarial = ficha.Cliente!.Value;
        var empresa = ficha.Empresa!.Value;
        var trabajador = ficha.Trabajador!.Value;
        var hoy = DiaDeNegocio.Hoy();
        var alta = new CrearCentroCommand(clienteEmpresarial, empresa, "Taller I3", null, null, null, null);
        Rechazo(await EnviarAsync(otro, D, alta), "Centro.ClienteNoEncontrado");
        Rechazo(await EnviarAsync(otro, D, alta with { ClienteId = contraparte.Cliente!.Value }), "Centro.EmpresaNoEncontrada");
        var creado = await EnviarAsync(propio, D, alta);
        creado.EsExitoso.Should().BeTrue();
        var centro = creado.Valor;
        Task<Centro> LeerCentroAsync() => EnBaseAsync(D, db => db.Centros.SingleAsync(c => c.Id == centro));
        var antes = await LeerCentroAsync();
        antes.Nombre.Should().Be(alta.Nombre);
        var editar = new EditarCentroCommand(centro, "Taller I3 norte", null, null, null, null, antes.Version);
        Rechazo(await EnviarAsync(otro, D, editar), "Centro.NoEncontrado");
        (await LeerCentroAsync()).Nombre.Should().Be(antes.Nombre);
        (await EnviarAsync(propio, D, editar)).EsExitoso.Should().BeTrue();
        (await LeerCentroAsync()).Nombre.Should().Be(editar.Nombre);

        var asignar = new CrearAsignacionCommand(trabajador, centro, hoy);
        Rechazo(await EnviarAsync(otro, D, asignar), "Asignacion.CentroNoEncontrado");
        Rechazo(await EnviarAsync(otro, D, asignar with { CentroId = contraparte.Centro!.Value }),
            "Asignacion.TrabajadorNoEncontrado");
        var asignada = await EnviarAsync(propio, D, asignar);
        asignada.EsExitoso.Should().BeTrue();
        Task<DateOnly?> BajaAsync() => EnBaseAsync(D, db => db.Asignaciones.Where(a => a.Id == asignada.Valor)
            .Select(a => a.FechaBaja).SingleAsync());
        var baja = new DarDeBajaAsignacionCommand(asignada.Valor, hoy);
        Rechazo(await EnviarAsync(otro, D, baja), "Asignacion.NoEncontrada");
        (await BajaAsync()).Should().BeNull();
        (await EnviarAsync(propio, D, baja)).EsExitoso.Should().BeTrue();
        (await BajaAsync()).Should().Be(hoy);

        await IncidenciaAsync(centro);
        await GestionAsync(centro, trabajador);
        await MacroAsync(clienteEmpresarial);
        await EmpresaSubcontratadaAsync(clienteEmpresarial, empresa);

        var actual = await LeerCentroAsync();
        actual.GestionCae.Should().Be(ModalidadGestionCae.ConGestionCae);
        var cambiar = new EstablecerGestionCaeCentroCommand(centro, ModalidadGestionCae.SinGestionCae, actual.Version);
        Rechazo(await EnviarAsync(otro, D, cambiar), "Centro.NoEncontrado");
        (await LeerCentroAsync()).GestionCae.Should().Be(actual.GestionCae);
        (await EnviarAsync(propio, D, cambiar)).EsExitoso.Should().BeTrue();
        (await LeerCentroAsync()).GestionCae.Should().Be(cambiar.Modalidad);
        var eliminar = new EliminarCentroCommand(centro);
        Rechazo(await EnviarAsync(otro, D, eliminar), "Centro.NoEncontrado");
        (await LeerCentroAsync()).EstaEliminado.Should().BeFalse();
        (await EnviarAsync(propio, D, eliminar)).EsExitoso.Should().BeTrue();
        (await EnBaseAsync(D, db => db.Centros.AnyAsync(c => c.Id == centro))).Should().BeFalse();
    }

    private async Task IncidenciaAsync(Guid centro)
    {
        var alta = new CrearIncidenciaCommand(centro, null, TipoIncidencia.Incumplimiento,
            GravedadIncidencia.Leve, DiaDeNegocio.Hoy(), "Incidencia I3");
        Rechazo(await EnviarAsync(otro, D, alta), "Incidencia.CentroNoEncontrado");
        var creada = await EnviarAsync(propio, D, alta);
        creada.EsExitoso.Should().BeTrue();
        var id = creada.Valor;
        Task<bool> ResueltaAsync() => EnBaseAsync(D, db => db.Incidencias.Where(i => i.Id == id)
            .Select(i => i.Resuelta).SingleAsync());
        var resolver = new MarcarResueltaIncidenciaCommand(id, true);
        Rechazo(await EnviarAsync(otro, D, resolver), "Incidencia.NoEncontrada");
        (await ResueltaAsync()).Should().BeFalse();
        (await EnviarAsync(propio, D, resolver)).EsExitoso.Should().BeTrue();
        (await ResueltaAsync()).Should().BeTrue();
        var eliminar = new EliminarIncidenciaCommand(id);
        Rechazo(await EnviarAsync(otro, D, eliminar), "Incidencia.NoEncontrada");
        (await ResueltaAsync()).Should().BeTrue();
        (await EnviarAsync(propio, D, eliminar)).EsExitoso.Should().BeTrue();
        (await EnBaseAsync(D, db => db.Incidencias.AnyAsync(i => i.Id == id))).Should().BeFalse();
    }

    private async Task GestionAsync(Guid centro, Guid trabajador)
    {
        var id = await EnBaseAsync(D, async db =>
        {
            var tipo = await db.TiposDocumento.Where(t => t.AmbitoAplicacion == AmbitoAplicacion.Trabajador)
                .Select(t => t.Id).FirstAsync();
            var gestion = new Gestion(trabajador, centro, tipo);
            db.Gestiones.Add(gestion);
            await db.SaveChangesAsync();
            return gestion.Id;
        });
        Task<DateTime?> CompletadaAsync() => EnBaseAsync(D, db => db.Gestiones.Where(g => g.Id == id)
            .Select(g => g.CompletadaEnUtc).SingleAsync());
        var completar = new CompletarGestionCommand(id, true);
        Rechazo(await EnviarAsync(otro, D, completar), "Gestion.NoEncontrada");
        (await CompletadaAsync()).Should().BeNull();
        (await EnviarAsync(propio, D, completar)).EsExitoso.Should().BeTrue();
        (await CompletadaAsync()).Should().NotBeNull();
        var eliminar = new EliminarGestionCommand(id);
        Rechazo(await EnviarAsync(otro, D, eliminar), "Gestion.NoEncontrada");
        (await CompletadaAsync()).Should().NotBeNull();
        (await EnviarAsync(propio, D, eliminar)).EsExitoso.Should().BeTrue();
        (await EnBaseAsync(D, db => db.Gestiones.AnyAsync(g => g.Id == id))).Should().BeFalse();
    }

    private async Task MacroAsync(Guid clienteEmpresarial)
    {
        var alta = new CrearMacroCommand("Respuesta I3", "<p>Gracias.</p>", clienteEmpresarial);
        Rechazo(await EnviarAsync(otro, D, alta), "Cliente.NoEncontrado");
        var creada = await EnviarAsync(propio, D, alta);
        creada.EsExitoso.Should().BeTrue();
        var macro = await EnBaseAsync(D, db => db.MacrosRespuesta.SingleAsync(m => m.Id == creada.Valor));
        var editar = new EditarMacroCommand(macro.Id, "Acuse I3", macro.CuerpoHtml, clienteEmpresarial, macro.Version);
        Rechazo(await EnviarAsync(otro, D, editar), "MacroRespuesta.NoEncontrada");
        Task<string> TituloAsync() => EnBaseAsync(D, db => db.MacrosRespuesta.Where(m => m.Id == macro.Id)
            .Select(m => m.Titulo).SingleAsync());
        (await TituloAsync()).Should().Be(alta.Titulo);
        (await EnviarAsync(propio, D, editar)).EsExitoso.Should().BeTrue();
        (await TituloAsync()).Should().Be(editar.Titulo);
    }

    private async Task EmpresaSubcontratadaAsync(Guid clienteEmpresarial, Guid empresa)
    {
        // La vuelta recorre el Tenant de la ida, que conserva la suya en la papelera: cada sentido usa otra
        // identidad para que el rechazo sea por el Id ajeno y no por el nombre o el CIF repetidos.
        var (nombre, cif) = string.CompareOrdinal(propio.NombreTenantOperador, otro.NombreTenantOperador) < 0
            ? ("Soldaduras Norte I3", "B10380194")
            : ("Soldaduras Sur I3", "B10380475");
        var alta = new CrearSubcontrataCommand(nombre, cif, [clienteEmpresarial], [empresa]);
        Rechazo(await EnviarAsync(otro, D, alta), "Subcontrata.ClienteNoEncontrado");
        Rechazo(await EnviarAsync(otro, D, alta with { ClienteIds = [datos.FichaDe(otro, D).Cliente!.Value] }),
            "Subcontrata.EmpresaNoEncontrada");
        var creada = await EnviarAsync(propio, D, alta);
        creada.EsExitoso.Should().BeTrue();
        var eliminar = new EliminarSubcontrataCommand(creada.Valor);
        Task<bool> ExisteAsync() => EnBaseAsync(D, db => db.Empresas.AnyAsync(e => e.Id == creada.Valor));
        Rechazo(await EnviarAsync(otro, D, eliminar), "Subcontrata.NoEncontrada");
        (await ExisteAsync()).Should().BeTrue();
        (await EnviarAsync(propio, D, eliminar)).EsExitoso.Should().BeTrue();
        (await ExisteAsync()).Should().BeFalse();
    }

    private async Task ExportacionAsync()
    {
        // La visita en curso de D empezó diez días antes de la fecha de demostración.
        var dia = ArnesPilotoOutbound.FechaDemostracion().AddDays(-10);
        var peticion = new ObtenerExtranjerosDelMesQuery(dia.Year, dia.Month);
        var excel = await datos.Arnes.ComoCuentaAsync(propio.NombreTenantOperador,
            propio.PrefijoCorreo + datos.CorreoDireccion, sp => sp.GetRequiredService<ISender>().Send(peticion));
        excel.SinCifras.Should().BeNull();
        excel.Filas.Select(f => f.TenantId).Should().Contain(propio.Tenants[D])
            .And.BeSubsetOf(propio.Tenants.Values).And.NotIntersectWith(otro.Tenants.Values);
        excel.Filas.Select(f => f.TrabajadorId).Should().NotIntersectWith(otro.Ids);
        (excel.IdsSinAlcanceCompleto ?? []).Should().NotIntersectWith(otro.Tenants.Values);
        _verificadas.Add(peticion.GetType());
    }

    private async Task PlantillaYPurgaAsync()
    {
        var versionId = await EnBaseAsync(D, async db =>
        {
            var tipoId = await db.TiposDocumento.Select(t => t.Id).FirstAsync();
            var plantilla = new PlantillaDocumento(OrigenPlantilla.Externa, "Ficha I3",
                AmbitoAplicacion.Trabajador, FormatoOrigenPlantilla.PdfVisual, tipoId);
            var version = new PlantillaDocumentoVersion(plantilla.Id, 1, $"i3/{plantilla.Id}.pdf", new string('a', 64));
            db.AddRange(plantilla, version);
            await db.SaveChangesAsync();
            return version.Id;
        });
        var consulta = new ObtenerPlantillaDocumentoVersionQuery(versionId);
        Rechazo(await EnviarAsync(otro, D, consulta), "Plantilla.VersionNoEncontrada");
        var detalle = await EnviarAsync(propio, D, consulta);
        detalle.EsExitoso.Should().BeTrue();
        detalle.Valor.PlantillaDocumentoVersionId.Should().Be(versionId);
        _verificadas.Add(consulta.GetType());

        // C tiene Administrador propio en ambos lados. Así la prueba de aislamiento compara
        // dos lecturas autorizadas, además de comprobar la denegación al Gestor CAE.
        var solicitudId = await EnBaseAsync(C, async db =>
        {
            var solicitud = new SolicitudPurga(TipoDatoPurgable.TrabajadoresDadosDeBaja, 1, DiaDeNegocio.Hoy().AddYears(-5));
            db.Add(solicitud);
            await db.SaveChangesAsync();
            return solicitud.Id;
        });
        var purga = new ObtenerSolicitudesPurgaQuery();
        Task<ResumenRetencionDto> ComoAdministradorAsync(LadoOperadorCae lado) =>
            datos.Arnes.ComoCuentaAsync(ReferenceEquals(lado, datos.Piloto) ? C : EscalaYAislamientoFixture.PrefijoTenantOtro + C,
                lado.PrefijoCorreo + CuentasPilotoOutbound.Locales.AdministradorT1,
                sp => sp.GetRequiredService<ISender>().Send(purga));

        (await EnviarAsync(propio, C, purga)).Solicitudes.Should().BeEmpty();
        (await ComoAdministradorAsync(propio)).Solicitudes.Select(x => x.Id).Should().Contain(solicitudId);
        (await ComoAdministradorAsync(otro)).Solicitudes.Select(x => x.Id).Should().NotContain(solicitudId);
        _verificadas.Add(purga.GetType());
    }

    private async Task HerramientasAsync()
    {
        var empresa = datos.FichaDe(propio, D).Empresa!.Value;
        using var pdf = new PdfDocument();
        pdf.AddPage();
        using var memoria = new MemoryStream();
        pdf.Save(memoria);
        var bytes = memoria.ToArray();
        var division = new PrepararDivisionPdfQuery(bytes, empresa);
        Rechazo(await EnviarAsync(otro, D, division), ObtenerCatalogoDivisionPdfQueryHandler.ErrorEmpresaNoGestionable);
        var preparado = await EnviarAsync(propio, D, division);
        preparado.EsExitoso.Should().BeTrue();
        preparado.Valor.NumeroPaginas.Should().Be(1);
        _verificadas.Add(division.GetType());

        var union = new UnirPdfQuery([new EntradaUnionSubida(bytes, "a.pdf"), new EntradaUnionSubida(bytes, "b.pdf")],
            propio.Tenants[D], empresa, null);
        Rechazo(await EnviarAsync(otro, D, union), ErroresUnirPdf.TenantCruzado);
        Rechazo(await EnviarAsync(otro, D, union with { TenantEsperadoId = otro.Tenants[D] }), ErroresUnirPdf.EmpresaNoGestionable);
        var unido = await EnviarAsync(propio, D, union);
        unido.EsExitoso.Should().BeTrue();
        using var resultado = unido.Valor;
        resultado.Estado.Should().Be(EstadoUnionPdf.Unido);
        resultado.NumeroPaginas.Should().Be(2);
        _verificadas.Add(union.GetType());
    }

    private async Task VisitaAsync()
    {
        var visita = await EnBaseAsync(C, db => db.Visitas.AsNoTracking().SingleAsync(v => v.Origen == OrigenVisita.Correo));
        // La clonación SQL copia las claves de archivo, pero el almacén cifra cada PDF para su Tenant
        // propietario. El segundo lado necesita sus propios binarios antes de exigir un ZIP positivo.
        if (ReferenceEquals(propio, datos.Otro))
            await SembrarArchivosAsync(visita.Id);
        var paquete = new ObtenerPaqueteDocumentalVisitaQuery(visita.Id);
        Rechazo(await EnviarAsync(otro, C, paquete), "Visita.NoEncontrada");
        var archivo = await EnviarAsync(propio, C, paquete);
        archivo.EsExitoso.Should().BeTrue();
        archivo.Valor.Contenido.Should().NotBeEmpty();
        _verificadas.Add(paquete.GetType());

        Task<Visita> LeerAsync() => EnBaseAsync(C, db => db.Visitas.AsNoTracking().SingleAsync(v => v.Id == visita.Id));
        var marcar = new MarcarNotificadoClienteCommand(visita.Id, !visita.NotificadoCliente, visita.Version);
        Rechazo(await EnviarAsync(otro, C, marcar), "Visita.NoEncontrada");
        (await LeerAsync()).Version.Should().Be(visita.Version);
        (await EnviarAsync(propio, C, marcar)).EsExitoso.Should().BeTrue();
        (await LeerAsync()).NotificadoCliente.Should().Be(marcar.Notificado);

        var cancelar = new CancelarVisitaCommand(visita.Id, "Fin de la prueba I3");
        Rechazo(await EnviarAsync(otro, C, cancelar), "Visita.NoEncontrada");
        (await LeerAsync()).EstaCancelada.Should().BeFalse();
        (await EnviarAsync(propio, C, cancelar)).EsExitoso.Should().BeTrue();
        (await LeerAsync()).EstaCancelada.Should().BeTrue();
    }

    private Task SembrarArchivosAsync(Guid visitaId) =>
        datos.ComoGestorEnAsync(propio, C, async sp =>
        {
            var db = sp.GetRequiredService<CaeManagerDbContext>();
            var almacen = sp.GetRequiredService<IFileStorageService>();
            var asistentes = db.VisitasTrabajadores.Where(v => v.VisitaId == visitaId).Select(v => v.TrabajadorId);
            var documentos = await db.Documentos.Operativos().AsTracking()
                .Where(d => d.ArchivoUrl != null && (d.TrabajadorId == null && d.EmpresaId != null && d.VehiculoId == null
                    || d.TrabajadorId != null && asistentes.Contains(d.TrabajadorId.Value))).ToListAsync();
            documentos.Should().NotBeEmpty();
            using var pdf = new PdfDocument();
            pdf.AddPage();
            using var salida = new MemoryStream();
            pdf.Save(salida);
            var bytes = salida.ToArray();
            foreach (var documento in documentos)
            {
                using var contenido = new MemoryStream(bytes, writable: false);
                documento.AdjuntarArchivo(await almacen.GuardarAsync(contenido, "visita.pdf"));
            }
            return await db.SaveChangesAsync();
        });

    private async Task AcreditacionAsync()
    {
        var (id, documentoId, dominio) = await EnBaseAsync(A, async db =>
        {
            var fila = await (from a in db.AcreditacionesDocumentoPlataforma.AsTracking()
                              join d in db.Documentos.Operativos() on a.DocumentoId equals d.Id
                              join c in db.CanalesGestionDocumental on a.CanalGestionDocumentalId equals c.Id
                              join p in db.DominiosProveedorPlataformaCae on c.ProveedorPlataformaCaeId equals p.ProveedorPlataformaCaeId
                              where a.Estado == EstadoAcreditacion.Subida
                              select new { Acreditacion = a, p.Dominio }).FirstAsync();
            fila.Acreditacion.DevolverAPendienteDeSubir();
            await db.SaveChangesAsync();
            return (fila.Acreditacion.Id, fila.Acreditacion.DocumentoId, fila.Dominio);
        });
        var entrega = new PrepararEntregaArchivoExtensionQuery(id, dominio);
        Rechazo(await EnviarAsync(otro, A, entrega), "Acreditacion.NoEncontrada");
        var archivo = await EnviarAsync(propio, A, entrega);
        archivo.EsExitoso.Should().BeTrue();
        archivo.Valor.DocumentoId.Should().Be(documentoId);
        _verificadas.Add(entrega.GetType());

        Task<AcreditacionDocumentoPlataforma> LeerAsync() => EnBaseAsync(A,
            db => db.AcreditacionesDocumentoPlataforma.AsNoTracking().SingleAsync(a => a.Id == id));
        var antes = await LeerAsync();
        var aceptar = new MarcarAcreditacionAceptadaCommand(id, VigenciaEnPlataforma.NoVenceAqui, antes.Version);
        Rechazo(await EnviarAsync(otro, A, aceptar), "Acreditacion.NoEncontrada");
        (await LeerAsync()).Version.Should().Be(antes.Version);
        (await EnviarAsync(propio, A, aceptar)).EsExitoso.Should().BeTrue();
        var aceptada = await LeerAsync();
        aceptada.Estado.Should().Be(EstadoAcreditacion.Aceptada);
        var rechazar = new MarcarAcreditacionRechazadaCommand(id, CausaRechazoAcreditacion.Ilegible, "Falta una página", aceptada.Version);
        Rechazo(await EnviarAsync(otro, A, rechazar), "Acreditacion.NoEncontrada");
        (await LeerAsync()).Version.Should().Be(aceptada.Version);
        (await EnviarAsync(propio, A, rechazar)).EsExitoso.Should().BeTrue();
        (await LeerAsync()).Estado.Should().Be(EstadoAcreditacion.Rechazada);
    }
}
