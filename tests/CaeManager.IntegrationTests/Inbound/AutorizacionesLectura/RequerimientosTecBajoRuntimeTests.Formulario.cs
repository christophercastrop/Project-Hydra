using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.FormulariosCentro;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Contactos;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.FormulariosCentro;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Plantillas;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.FileStorage;
using CaeManager.Infrastructure.Inbound.FormulariosCentro;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Plantillas;
using CaeManager.IntegrationTests.DocumentosIa;
using CaeManager.Web.Reportes;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class RequerimientosTecBajoRuntimeTests
{
    [Fact]
    public async Task Descargar_formulario_exige_asignacion_confirmada_y_relee_la_publicacion_despues_de_abrir()
    {
        GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();
        using var documento = new PdfDocument();
        documento.AddPage();
        using var salida = new MemoryStream();
        documento.Save(salida);
        var pdf = salida.ToArray();
        var persona = await CrearTrabajadoraAsignadaAsync();
        await using (var tec = Contexto(_tec.Id))
        {
            tec.ParametrosSistema.Add(new CaeManager.Domain.Configuracion.ParametroSistema(30, 7));
            var empresaId = await tec.Empresas.Select(e => e.Id).SingleAsync();
            var ana = ContactoAgenda.DeEmpresa(empresaId, "Ana Martín", "ana@example.invalid");
            ana.EstablecerRoles([RolContacto.RepresentanteLegal, RolContacto.ResponsablePrl]);
            var luisa = ContactoAgenda.DeEmpresa(empresaId, "Luisa Gil", "luisa@example.invalid");
            luisa.EstablecerRoles([RolContacto.ResponsablePrl]);
            tec.AddRange(ana, luisa);
            await tec.SaveChangesAsync();
        }
        await using var origen = Contexto(_tce.Id);
        var tipo = new TipoDocumento("Formulario de acceso", null, false, 10, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        tipo.EstablecerGrupo(GrupoTipoDocumento.FormacionPrl);
        origen.Add(tipo);
        await origen.SaveChangesAsync();
        var requisitos = await origen.PlantillasRequisitos.Include(p => p.Requisitos)
            .SingleAsync(p => p.CentroId == _centro && p.Activa);
        var nivel = requisitos.AnadirRequisito(tipo, null,
            Basicos with { AmbitoDocumento = AmbitoDocumentoRequisito.EspecificoCentro });
        var plantilla = new PlantillaDocumento(OrigenPlantilla.Externa, "Ficha", AmbitoAplicacion.Trabajador,
            FormatoOrigenPlantilla.PdfVisual, tipo.Id, centroId: _centro, clienteId: _cliente);
        origen.Add(plantilla);
        await origen.SaveChangesAsync();
        var version = new PlantillaDocumentoVersion(plantilla.Id, 1, $"{_tce.Id:N}/ficha.pdf", Convert.ToHexString(SHA256.HashData(pdf)));
        var nombre = new PlantillaElemento(version.Id, TipoElementoPlantilla.Texto, 1, 15, 15, 200, 15, "Nombre",
            FuenteDatoPlantilla.TrabajadorNombreCompleto);
        var representante = new PlantillaElemento(version.Id, TipoElementoPlantilla.Texto, 1, 15, 350, 200, 15,
            "Representante legal", FuenteDatoPlantilla.EmpresaRepresentanteLegal, obligatorio: true);
        var responsable = new PlantillaElemento(version.Id, TipoElementoPlantilla.Texto, 1, 15, 380, 200, 15,
            "Responsable PRL", FuenteDatoPlantilla.EmpresaResponsablePrl, obligatorio: true);
        version.EstablecerElementos([nombre, representante, responsable]);
        var ahora = DateTime.UtcNow;
        version.Confirmar(_usuarioTce, ahora);
        origen.Add(version);
        await origen.SaveChangesAsync();
        plantilla.EstablecerVersionActual(version.Id);
        await origen.SaveChangesAsync();
        var publicacion = PublicacionFormularioCentro.Publicar(requisitos, nivel.Id, tipo, plantilla, version,
            "es", [], [nombre.Id], 10, 25, _usuarioTce, ahora);
        var individual = PublicacionFormularioCentro.Publicar(requisitos, nivel.Id, tipo, plantilla, version,
            "ca", [responsable.Id], [], null, null, _usuarioTce, ahora);
        origen.AddRange(publicacion, individual);
        await origen.SaveChangesAsync();

        var tenant = new TenantActualAmbiental { TenantId = _tec.Id };
        var usuario = new CurrentUserServiceFalso(_usuarioTec, Roles.Administrador, _tec.Id, papel: PapelActivo.TenantDeOrigen);
        var cuentas = new CuentaDeFormulario(_usuarioTec, _tec.Id);
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena))
            .AddInterceptors(new AuditoriaInterceptor(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioTec))),
                new TenantSelladoInterceptor(tenant))
            .AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinSeleccion(), usuario,
                BaseDatosPostgresDePruebas.FirmanteContextoRls)).Options;
        await using var db = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
        var puerta = new AutorizacionInbound(usuario);
        var consulta = new ObtenerRequerimientosTecQueryHandler(new LectorRequerimientosTecEnBase(db),
            db, db, db, db, db, db, usuario, puerta, new LectorVeredictosTecEnBase(db));
        var almacen = new AlmacenFormulario(pdf, _tce.Id);
        var lector = new LectorArchivoFormularioCentroTecEnBase(db, new AdaptadorAlmacenOriginalesInbound(almacen));
        var memoria = new PresupuestoMemoriaDocumentos(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
        var lectorPdf = LectorPdfDePruebas.Crear();
        var medidor = new MedidorPaginasPdfEnProcesoAparte(lectorPdf);
        var handler = new DescargarFormularioCentroTecQueryHandler(puerta, tenant, usuario, new RequisitosDelPlan(consulta),
            lector, db, db, new CaeManager.Application.Contactos.NombresDeEmpresaPropia(db, db, tenant),
            memoria, new CompositorFormularioCentroEnProcesoAparte(lectorPdf));
        var peticion = new DescargarFormularioCentroTecQuery(_activo, publicacion.Id, "es", [persona], []);
        (await handler.Handle(peticion, default)).Should().BeNull("la asignación está pendiente");
        almacen.Aperturas.Should().Be(0);
        var asignacion = await db.AsignacionesTrabajadorContratoAcceso.Select(a => a.Id).SingleAsync();
        await using (var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena)))
        {
            await conexion.OpenAsync();
            await using var tx = await conexion.BeginTransactionAsync();
            await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tce.Id, tenantOrigenId: _tce.Id,
                usuarioId: _usuarioTce, local: true, transaccion: tx);
            await using var decidir = new NpgsqlCommand(
                "SELECT public.app_inbound_tce_decidir_asignacion(@contrato, @asignacion, true, false)", conexion, tx);
            decidir.Parameters.AddWithValue("contrato", _activo);
            decidir.Parameters.AddWithValue("asignacion", asignacion);
            await decidir.ExecuteScalarAsync();
            await tx.CommitAsync();
        }

        await using (var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead))
        {
            (await handler.Handle(peticion, default)).Should().BeNull();
            await tx.RollbackAsync();
        }
        (await handler.Handle(peticion with { Trabajadores = [persona, Guid.NewGuid()] }, default)).Should().BeNull();
        (await handler.Handle(peticion with { Idioma = "fr" }, default)).Should().BeNull();
        (await handler.Handle(peticion with { PublicacionId = version.Id }, default)).Should().BeNull();
        almacen.Aperturas.Should().Be(0);
        using (var descarga = await handler.Handle(peticion, default))
        {
            descarga.Should().NotBeNull();
            descarga!.VersionId.Should().Be(version.Id);
            var copia = descarga.Copias.Single();
            copia.Trabajadores.Should().Equal(persona);
            copia.ObligatoriosVacios.Should().Equal(new CasillaPendienteTec(responsable.Id, null));
            copia.Pdf.Should().NotEqual(pdf);
            using var generado = PdfReader.Open(new MemoryStream(copia.Pdf), PdfDocumentOpenMode.Import);
            generado.PageCount.Should().Be(1);
            memoria.Reservado.Should().Be(copia.Pdf.Length);
        }
        memoria.Reservado.Should().Be(0);
        (await handler.Handle(peticion with { Ediciones = [new(nombre.Id, persona, "Otro")] }, default)).Should().BeNull();
        almacen.Contenido = [1, 2, 3];
        (await handler.Handle(peticion, default)).Should().BeNull();
        almacen.Contenido = pdf;
        // Si no consta que el proceso que recibió el PDF terminara, su memoria no se devuelve.
        var retenida = new PresupuestoMemoriaDocumentos(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
        var descargar = () => new DescargarFormularioCentroTecQueryHandler(puerta, tenant, usuario, new RequisitosDelPlan(consulta),
            lector, db, db, new CaeManager.Application.Contactos.NombresDeEmpresaPropia(db, db, tenant),
            retenida, new ProcesoQueNoConstaTerminado()).Handle(peticion, default);
        await descargar.Should().ThrowAsync<PresupuestoMemoriaAgotadoException>();
        retenida.Reservado.Should().BePositive();
        var registro = new GeneracionesFormularioCentroTec(db);
        var generar = new GenerarFormularioCentroTecCommandHandler(puerta, tenant, usuario,
            new RequisitosDelPlan(consulta, handler), almacen, registro, new TransaccionDeComando(db),
            NullLogger<GenerarFormularioCentroTecCommandHandler>.Instance, cuentas);
        var copias = db.Set<GeneracionFormularioCentroTec>().AsNoTracking();
        (await copias.CountAsync()).Should().Be(0);
        almacen.Tenant = _tec.Id;
        using (var guardado = (await generar.Handle(new(peticion), default)).Valor)
        {
            var fila = await copias.SingleAsync();
            guardado.Generaciones.Should().Equal(fila.Id);
            fila.Asignaciones.Should().Equal(asignacion);
            fila.TenantId.Should().Be(_tec.Id);
            fila.TenantTceId.Should().Be(_tce.Id);
            fila.DestinatarioCentroId.Should().Be(_centro);
            fila.ConAvisos.Should().BeTrue();
            fila.HuellaSha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(guardado.Copias.Single().Pdf)));
            (await db.RegistrosAuditoria.CountAsync(r => r.EntidadId == fila.Id)).Should().Be(1);
            (await origen.Set<GeneracionFormularioCentroTec>().AnyAsync()).Should().BeFalse();
            var otra = new GeneracionFormularioCentroTec(_tec.Id, _tce.Id, Guid.NewGuid(), _activo,
                fila.EmpresaId, fila.RequisitoId, fila.TipoDocumentoTceId, fila.PublicacionId, fila.VersionOrigenId,
                fila.NumeroVersion, fila.Idioma, $"{_tec.Id:N}/otra.pdf", fila.HuellaSha256, _usuarioTec,
                DateTime.UtcNow, true, [asignacion]);
            (await registro.GuardarAsync([otra], default)).Should().BeFalse();
            db.ChangeTracker.Clear();
            var devoluciones = new DevolucionesFormularioCentroTec(db);
            SubirFormularioCentroTecCommandHandler Subida(CaeManagerDbContext contexto, AlmacenFormulario destino) =>
                new(puerta, tenant, usuario, destino, new DevolucionesFormularioCentroTec(contexto),
                    new TransaccionDeComando(contexto), memoria, medidor,
                    NullLogger<SubirFormularioCentroTecCommandHandler>.Instance, cuentas);
            var subir = Subida(db, almacen);
            SubirFormularioCentroTecCommand Enviar(byte[] contenido, Guid? anterior = null) =>
                new(guardado.Generaciones.Single(), anterior, new MemoryStream(contenido, writable: false), contenido.Length);
            (await subir.Handle(Enviar(guardado.Copias.Single().Pdf), default)).Error.Should()
                .Be(SubirFormularioCentroTecCommandHandler.SinCambios);
            (await subir.Handle(Enviar([1, 2, 3]), default)).Error.Should().Be(SubirFormularioCentroTecCommandHandler.PdfInvalido);
            (await subir.Handle(Enviar("%PDF-1.7\ntexto\n%%EOF"u8.ToArray()), default)).Error.Should()
                .Be(SubirFormularioCentroTecCommandHandler.PdfInvalido);
            (await subir.Handle(Enviar(pdf) with { Longitud = pdf.Length - 1 }, default)).Error.Should()
                .Be(SubirFormularioCentroTecCommandHandler.PdfInvalido);
            var retenidaAlSubir = new PresupuestoMemoriaDocumentos(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
            var subirSinConstancia = () => new SubirFormularioCentroTecCommandHandler(puerta, tenant, usuario, almacen, devoluciones,
                new TransaccionDeComando(db), retenidaAlSubir, new ProcesoQueNoConstaTerminado(),
                NullLogger<SubirFormularioCentroTecCommandHandler>.Instance, cuentas).Handle(Enviar(pdf), default);
            await subirSinConstancia.Should().ThrowAsync<PresupuestoMemoriaAgotadoException>();
            retenidaAlSubir.Reservado.Should().BePositive();
            almacen.Claves.Should().HaveCount(1);
            var primera = (await subir.Handle(Enviar(pdf), default)).Valor;
            primera.NumeroVersion.Should().Be(1);
            primera.EdicionAnterior.Should().BeFalse();
            (await subir.Handle(Enviar(pdf, primera.DevolucionId), default)).Error.Should()
                .Be(SubirFormularioCentroTecCommandHandler.SinCambios);
            (await origen.Set<DevolucionFormularioCentroTec>().AnyAsync()).Should().BeFalse();

            var listar = new ObtenerCopiasFormularioCentroTecQueryHandler(puerta, tenant, usuario, devoluciones);
            var abrir = new DescargarCopiaFormularioCentroTecQueryHandler(puerta, tenant, usuario, devoluciones, almacen, memoria);
            var consultaCopias = new ObtenerCopiasFormularioCentroTecQuery(_activo, fila.RequisitoId);
            var pagina = await listar.Handle(consultaCopias, default);
            var resumen = pagina!.Copias.Single();
            resumen.GeneracionId.Should().Be(fila.Id);
            resumen.Trabajadores.Should().Equal(persona);
            resumen.UltimaDevolucionId.Should().Be(primera.DevolucionId);
            resumen.VersionDevuelta.Should().Be(1);
            pagina.Siguiente.Should().BeNull();
            (await listar.Handle(consultaCopias with { TrabajadorId = persona }, default))!.Copias.Should().ContainSingle();
            (await listar.Handle(consultaCopias with { TrabajadorId = Guid.NewGuid() }, default))!.Copias.Should().BeEmpty();
            (await listar.Handle(consultaCopias with { ContratoAccesoId = Guid.NewGuid() }, default))!.Copias.Should().BeEmpty();
            (await listar.Handle(consultaCopias with { AntesDe = new(fila.GeneradoEnUtc, fila.Id) }, default))!
                .Copias.Should().BeEmpty();
            var solicitud = new DescargarCopiaFormularioCentroTecQuery(_activo, fila.RequisitoId, fila.Id);
            (await abrir.Handle(solicitud with { RequisitoId = Guid.NewGuid() }, default)).Should().BeNull();
            (await abrir.Handle(solicitud with { DevolucionId = Guid.NewGuid() }, default)).Should().BeNull();
            using (var original = await abrir.Handle(solicitud, default))
                original!.Pdf.Should().Equal(guardado.Copias.Single().Pdf);
            var firmada = solicitud with { DevolucionId = primera.DevolucionId };
            byte[] temporal;
            using (var devuelta = await abrir.Handle(firmada, default))
            {
                temporal = devuelta!.Pdf;
                temporal.Should().Equal(pdf);
            }
            temporal.Should().OnlyContain(b => b == 0);
            almacen.Alterar = true;
            (await abrir.Handle(firmada, default)).Should().BeNull("la huella almacenada no coincide");
            almacen.Alterar = false;

            // Una segunda sesión corrige mientras la primera todavía escribe el archivo.
            var segundoAlmacen = new AlmacenFormulario(pdf, _tce.Id) { Tenant = _tec.Id };
            Guid ganadora = Guid.Empty;
            almacen.AlGuardar = async () =>
            {
                await using var paralelo = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
                var resultado = await Subida(paralelo, segundoAlmacen).Handle(Enviar([.. pdf, 10], primera.DevolucionId), default);
                ganadora = resultado.Valor.DevolucionId;
                resultado.Valor.NumeroVersion.Should().Be(2);
            };
            almacen.AlRecuperar = async () =>
            {
                (await subir.Handle(Enviar([.. pdf, 13, 10], primera.DevolucionId), default)).Error.Should()
                    .Be(SubirFormularioCentroTecCommandHandler.Desactualizado);
            };
            (await abrir.Handle(firmada, default)).Should().BeNull("otra sesión corrigió el archivo durante su descarga");
            almacen.AlRecuperar = null;
            (await abrir.Handle(firmada, default)).Should().BeNull("la versión anterior no debe entregarse como actual");
            (await listar.Handle(consultaCopias, default))!.Copias.Single().UltimaDevolucionId.Should().Be(ganadora);
            almacen.AlGuardar = null;
            almacen.Claves.Should().HaveCount(2, "solo se compensa la escritura que perdió la carrera");
            segundoAlmacen.Claves.Should().ContainSingle();
            var estado = await devoluciones.ObtenerAsync(fila.Id, default);
            estado!.Ultima!.Id.Should().Be(ganadora);
            estado.Ultima.AnteriorId.Should().Be(primera.DevolucionId);
            (await db.Set<DevolucionFormularioCentroTec>().CountAsync()).Should().Be(2);
            (await db.RegistrosAuditoria.CountAsync(r => r.EntidadId == ganadora)).Should().Be(1);
            var obsoleta = DevolucionFormularioCentroTec.Registrar(fila, null, null, $"{_tec.Id:N}/intento.pdf",
                new string('a', 64), _usuarioTec, DateTime.UtcNow);
            (await devoluciones.GuardarAsync(obsoleta, default)).Should().BeFalse("la base tampoco permite repetir la primera versión");
            db.ChangeTracker.Clear();
            FluentActions.Invoking(() => DevolucionFormularioCentroTec.Registrar(fila, estado.Ultima, ganadora,
                $"{_tec.Id:N}/atrasada.pdf", new string('b', 64), _usuarioTec, estado.Ultima.SubidoEnUtc.AddMinutes(-1)))
                .Should().Throw<ArgumentException>();
        }
        memoria.Reservado.Should().Be(0);
        almacen.AlAbrir = async () =>
        {
            var vigencia = new DevolucionesFormularioCentroTec(db);
            var recuperar = new DescargarCopiaFormularioCentroTecQueryHandler(puerta, tenant, usuario, vigencia, almacen, memoria);
            var guardada = await copias.SingleAsync();
            almacen.AlRecuperar = async () =>
            {
                publicacion.Retirar(_usuarioTce, DateTime.UtcNow);
                await origen.SaveChangesAsync();
            };
            (await recuperar.Handle(new(_activo, guardada.RequisitoId, guardada.Id), default)).Should()
                .BeNull("se retiró la publicación durante la lectura de la copia sin firma");
            almacen.AlRecuperar = null;
        };
        (await handler.Handle(peticion, default)).Should().BeNull("la publicación se retiró al abrir el archivo");
        (await new DevolucionesFormularioCentroTec(db).ObtenerAsync((await copias.SingleAsync()).Id, default))
            .Should().BeNull("se retiró la única publicación para este idioma");
        almacen.Aperturas.Should().Be(5);
        almacen.AlAbrir = null;
        var republicada = PublicacionFormularioCentro.Publicar(requisitos, nivel.Id, tipo, plantilla, version,
            "es", [], [nombre.Id], 10, 25, _usuarioTce, DateTime.UtcNow);
        origen.Add(republicada);
        await origen.SaveChangesAsync();
        var anterior = await db.Set<DevolucionFormularioCentroTec>().SingleAsync(d => d.NumeroVersion == 2);
        var actualizada = new SubirFormularioCentroTecCommandHandler(puerta, tenant, usuario,
            new AlmacenFormulario(pdf, _tce.Id) { Tenant = _tec.Id }, new DevolucionesFormularioCentroTec(db),
            new TransaccionDeComando(db), memoria, medidor,
            NullLogger<SubirFormularioCentroTecCommandHandler>.Instance, cuentas);
        var recibo = await actualizada.Handle(new(anterior.GeneracionId, anterior.Id,
            new MemoryStream(pdf, writable: false), pdf.Length), default);
        recibo.Valor.NumeroVersion.Should().Be(3);
        recibo.Valor.EdicionAnterior.Should().BeTrue();
        var personal = peticion with
        {
            PublicacionId = individual.Id,
            Idioma = "ca",
            Ediciones = [new(responsable.Id, persona, "Ana Martín")]
        };
        (await handler.Handle(personal with { Ediciones = [personal.Ediciones[0], personal.Ediciones[0]] }, default)).Should().BeNull();
        var demasiadoLargo = new string('x', PlantillaElemento.LongitudMaximaValorConstante + 1);
        (await handler.Handle(personal with { Ediciones = [new(responsable.Id, persona, demasiadoLargo)] }, default)).Should().BeNull();
        almacen.Aperturas.Should().Be(5);
        using (var descarga = await handler.Handle(personal, default))
        {
            descarga.Should().NotBeNull();
            descarga!.Copias.Single().ObligatoriosVacios.Should().BeEmpty();
        }
        almacen.AlGuardar = async () =>
        {
            await using var tec = Contexto(_tec.Id);
            var vigente = await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.Id == asignacion);
            vigente.Retirar(_usuarioTec, DateTime.UtcNow);
            await tec.SaveChangesAsync();
        };
        (await generar.Handle(new(personal), default)).EsExitoso.Should().BeFalse("la asignación se retiró durante el guardado");
        almacen.Claves.Should().BeEquivalentTo((await copias.SingleAsync()).ArchivoUrl,
            (await db.Set<DevolucionFormularioCentroTec>().SingleAsync(d => d.NumeroVersion == 1)).ArchivoUrl);
        (await handler.Handle(personal, default)).Should().BeNull("ya no hay una asignación vigente");
        (await new DevolucionesFormularioCentroTec(db).ObtenerAsync(anterior.GeneracionId, default)).Should().BeNull();
        almacen.Aperturas.Should().Be(7);
        memoria.Reservado.Should().Be(0);
    }

    // Este escenario de persistencia no siembra Identity. Solo admite la cuenta de la copia.
    private sealed class CuentaDeFormulario(Guid actor, Guid origen) : IAdministradorDelTenantPropietario
    {
        public Task<bool> EsAdministradorEnBaseAsync(Guid usuarioId, Guid tenantId, CancellationToken cancellationToken = default)
            => Task.FromResult(usuarioId == actor && tenantId == origen);
    }

    private sealed class AlmacenFormulario(byte[] pdf, Guid propietario) : IAlmacenArchivosDelTenantPropietario, IFileStorageService
    {
        public Guid Tenant { get; set; }
        public List<string> Claves { get; } = [];
        private readonly Dictionary<string, byte[]> _archivos = [];
        public Func<Task>? AlRecuperar { get; set; }
        public bool Alterar { get; set; }
        public Func<Task>? AlGuardar { get; set; }
        public async Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
        {
            if (AlGuardar is not null)
                await AlGuardar();
            var clave = $"{Tenant:N}/{Guid.NewGuid():N}.pdf";
            Claves.Add(clave);
            using var copia = new MemoryStream();
            await contenido.CopyToAsync(copia, cancellationToken);
            _archivos.Add(clave, copia.ToArray());
            return clave;
        }
        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Claves.Remove(identificador).Should().BeTrue();
            _archivos.Remove(identificador).Should().BeTrue();
            return Task.CompletedTask;
        }
        public async Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default)
        {
            if (AlRecuperar is not null)
                await AlRecuperar();
            return new MemoryStream(Alterar ? [1] : _archivos[identificador], writable: false);
        }
        public int Aperturas { get; private set; }
        public Func<Task>? AlAbrir { get; set; }
        public byte[] Contenido { get; set; } = pdf;
        public async Task<Stream> AbrirDelTenantPropietarioAsync(string identificador, Guid tenantPropietarioId,
            CancellationToken cancellationToken = default, long? maximoBytes = null)
        {
            tenantPropietarioId.Should().Be(propietario);
            identificador.Should().Be($"{propietario:N}/ficha.pdf");
            maximoBytes.Should().Be(LimitesArchivoSubido.TamanoMaximoBytes);
            Aperturas++;
            if (AlAbrir is not null)
                await AlAbrir();
            return new MemoryStream(Contenido, writable: false);
        }
    }

    private sealed class RequisitosDelPlan(ObtenerRequerimientosTecQueryHandler consulta,
        DescargarFormularioCentroTecQueryHandler? descarga = null) : ISender
    {
        public async Task<T> Send<T>(IRequest<T> request, CancellationToken cancellationToken = default) =>
            request is DescargarFormularioCentroTecQuery d ? (T)(object)(await descarga!.Handle(d, cancellationToken))! :
            request is ObtenerRequerimientosTecQuery q ? (T)(object)await consulta.Handle(q, cancellationToken) : throw new NotSupportedException();

        public Task Send<T>(T request, CancellationToken cancellationToken = default) where T : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<T> CreateStream<T>(IStreamRequest<T> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class SinSeleccion : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }

    private sealed class ProcesoQueNoConstaTerminado : IMedidorPaginasPdf, ICompositorFormularioCentroPdf
    {
        public Task<Result<IReadOnlyList<TamanoPaginaPdf>>> MedirAsync(byte[] contenidoPdf, CancellationToken cancellationToken = default) =>
            throw new EntradaPdfRetenidaException();

        public Task<Result<IReadOnlyList<ResultadoRellenoPlantilla>>> ComponerAsync(byte[] original, FormatoOrigenPlantilla formato,
            IReadOnlyList<IReadOnlyList<ElementoRellenoPlantilla>> copias, IReadOnlySet<Guid> abiertos,
            int? paginaTabla, int repeticiones, CancellationToken ct) => throw new EntradaPdfRetenidaException();
    }
}
