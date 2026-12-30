using CaeManager.Application.BusquedaGlobal.Queries.BuscarGlobal;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.PaqueteDocumental;
using Microsoft.EntityFrameworkCore;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentos;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Plantillas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Arranque;
using CaeManager.IntegrationTests.BusquedaGlobal;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Documentos;

/// <summary>
/// Un Trabajador que entra en Centros de dos Clientes empresariales reúne en su ficha los Documentos generados para cada uno. El usuario
/// con rol Cliente lee los de su Cliente empresarial y los que valen para todos, con el servicio de alcance real y el rol de ejecución de la
/// aplicación, así que con RLS.
/// </summary>
public class DocumentosDeOtroClienteConRolClienteTests : IAsyncLifetime
{
    private readonly TenantActualAmbiental _tenantActual = new() { TenantId = Guid.NewGuid() };
    private readonly Guid _usuarioId = Guid.NewGuid();
    private ArnesDeArranqueRuntime _arnes = null!;

    private Guid _propio;
    private Guid _deOtro;
    private Guid _deOtroDeLaEmpresa;
    private Guid _valeParaTodos;
    private Guid _subidoAMano;
    private Guid _renovacionDelDeOtro;
    private Guid _renovacionDelPropio;
    private Guid _atadoAOtroSinCentro;

    private Guid[] Todos => [_propio, _deOtro, _deOtroDeLaEmpresa, _valeParaTodos, _subidoAMano, _renovacionDelDeOtro, _renovacionDelPropio, _atadoAOtroSinCentro];
    private Guid[] LosDelUsuarioDeCliente => [_propio, _valeParaTodos, _subidoAMano, _renovacionDelPropio];

    public async Task InitializeAsync()
    {
        _arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, tenantActualPersonalizado: _tenantActual);
        await SembrarAsync();
    }

    private async Task SembrarAsync()
    {
        await using var scope = _arnes.Servicios.CreateAsyncScope();
        var contexto = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();

        var cliente = Empresa.CrearComoCliente("Cliente del Portal S.L.", "B10380194", false, null, null);
        var otroCliente = Empresa.CrearComoCliente("Otro Cliente S.L.", "B10380202", false, null, null);
        var contratista = new Empresa("Contratista S.L.", "B10380186");
        contexto.Empresas.AddRange(cliente, otroCliente, contratista);
        await contexto.SaveChangesAsync();

        var centro = new Centro(cliente.Id, contratista.Id, "Centro del portal");
        var otroCentro = new Centro(otroCliente.Id, contratista.Id, "Centro de otro");
        var trabajador = Trabajador.DeEmpresa(contratista.Id, "Nora", "Vidal", "22334455Y");
        var tipo = new TipoDocumento("Entrega de EPI", 12, true, 1, AmbitoAplicacion.Trabajador);
        var tipoDeEmpresa = new TipoDocumento("Entrega de normas", 12, true, 2, AmbitoAplicacion.Empresa);
        contexto.AddRange(centro, otroCentro, trabajador, tipo, tipoDeEmpresa);
        await contexto.SaveChangesAsync();

        contexto.Asignaciones.AddRange(
            new Asignacion(trabajador.Id, centro.Id, new DateOnly(2026, 1, 1)), new Asignacion(trabajador.Id, otroCentro.Id, new DateOnly(2026, 1, 1)));
        contexto.ParametrosSistema.Add(new ParametroSistema(30, 15));
        contexto.Users.Add(new ApplicationUser
        {
            Id = _usuarioId,
            UserName = $"portal-{_usuarioId:N}@ejemplo.test",
            Email = $"portal-{_usuarioId:N}@ejemplo.test",
            ClienteId = cliente.Id,
            TenantId = _tenantActual.TenantId!.Value
        });

        var conDatosDelCliente = Plantilla(contexto, tipo, FuenteDatoPlantilla.CentroNombre);
        var sinDatosDelCliente = Plantilla(contexto, tipo, FuenteDatoPlantilla.TrabajadorDni);
        var atadaAOtro = Plantilla(contexto, tipo, FuenteDatoPlantilla.TrabajadorDni, otroCliente.Id);
        await contexto.SaveChangesAsync();

        Guid Agregar(bool deEmpresa, int dia, Guid? version, Guid? centroId)
        {
            var emision = new DateOnly(2026, 1, dia);
            var vigencia = VigenciaDocumento.VenceEl(new DateOnly(2027, 1, 1));
            var documento = deEmpresa
                ? Documento.DeEmpresa(contratista.Id, tipoDeEmpresa.Id, emision, vigencia)
                : Documento.DeTrabajador(trabajador.Id, tipo.Id, emision, vigencia);
            contexto.Documentos.Add(documento);
            if (version is { } v)
                contexto.DocumentosGenerados.Add(new DocumentoGenerado(
                    v, documento.Id, "{}", _usuarioId, DateTime.UtcNow, deEmpresa ? null : trabajador.Id, deEmpresa ? contratista.Id : null, centroId));
            return documento.Id;
        }

        _propio = Agregar(false, 1, conDatosDelCliente, centro.Id);
        _deOtro = Agregar(false, 2, conDatosDelCliente, otroCentro.Id);
        _valeParaTodos = Agregar(false, 3, sinDatosDelCliente, otroCentro.Id);
        _subidoAMano = Agregar(false, 4, null, null);
        _deOtroDeLaEmpresa = Agregar(true, 5, conDatosDelCliente, otroCentro.Id);
        _atadoAOtroSinCentro = Agregar(false, 6, atadaAOtro, null);

        // Generado, renovado con el firmado y vuelto a renovar. El primero de la cadena ajena además se elimina.
        Guid Renovar(Guid id, int dia, bool eliminarElPrimero)
        {
            var primero = contexto.Documentos.Local.Single(d => d.Id == id);
            var anterior = primero;
            foreach (var paso in Enumerable.Range(0, 2))
            {
                var nuevo = Documento.DeTrabajador(
                    trabajador.Id, tipo.Id, new DateOnly(2026, 1, dia + paso), VigenciaDocumento.VenceEl(new DateOnly(2027, 1, 1)));
                contexto.Documentos.Add(nuevo);
                anterior.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
                anterior = nuevo;
            }

            if (eliminarElPrimero)
                primero.MarcarComoEliminado(_usuarioId);
            return anterior.Id;
        }

        _renovacionDelDeOtro = Renovar(Agregar(false, 7, conDatosDelCliente, otroCentro.Id), 8, eliminarElPrimero: true);
        _renovacionDelPropio = Renovar(Agregar(false, 10, conDatosDelCliente, centro.Id), 11, eliminarElPrimero: false);
        await contexto.SaveChangesAsync();
    }

    [Fact]
    public async Task El_original_eliminado_sigue_acotando_la_renovacion_en_cada_Tenant_propietario()
    {
        var a = _tenantActual.TenantId!.Value;
        var b = Guid.NewGuid();
        var otra = new DocumentosDeOtroClienteConRolClienteTests { _arnes = _arnes };
        otra._tenantActual.TenantId = b;
        _tenantActual.TenantId = b;
        try
        {
            await otra.SembrarAsync();
            await using var segundo = _arnes.Servicios.CreateAsyncScope();
            var db = segundo.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            (await DocumentosHechosParaOtroCliente.TodosLosAjenosAsync(db, db, db, db, b, [], default))
                .Should().Contain(otra._renovacionDelDeOtro).And.NotContain(_renovacionDelDeOtro);
        }
        finally
        {
            _tenantActual.TenantId = a;
        }

        await using var scope = _arnes.Servicios.CreateAsyncScope();
        var contexto = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        (await DocumentosHechosParaOtroCliente.TodosLosAjenosAsync(contexto, contexto, contexto, contexto, a, [], default))
            .Should().Contain(_renovacionDelDeOtro).And.NotContain(otra._renovacionDelDeOtro);
        (await DocumentosHechosParaOtroCliente.FiltrarAsync(
            contexto, contexto, contexto, contexto, a, [_renovacionDelDeOtro, otra._renovacionDelDeOtro], null, default)).Ajenos
            .Should().BeEquivalentTo(new[] { _renovacionDelDeOtro },
                "el recorrido inverso también conserva el Tenant propietario y llega al generado de baja");
        var alcance = Alcance(contexto, Roles.Cliente);
        var ficha = new ObtenerDocumentoPorIdQueryHandler(contexto, contexto, contexto, contexto, contexto, contexto, alcance);
        foreach (var id in new[] { _renovacionDelDeOtro, otra._renovacionDelDeOtro })
            (await ficha.Handle(new ObtenerDocumentoPorIdQuery(id), default)).Should().BeNull();
        var listado = await new ObtenerDocumentosQueryHandler(
                contexto, contexto, contexto, contexto, contexto, contexto, contexto, alcance, contexto, contexto)
            .Handle(new ObtenerDocumentosQuery(null, null, null, TamanoPagina: 50), default);
        listado.Elementos.Select(d => d.Id).Should().BeEquivalentTo(LosDelUsuarioDeCliente);

        // Se observa la consulta real antes de ejecutarla para que la RLS no oculte la pérdida del Where.
        var metodo = typeof(DocumentosHechosParaOtroCliente).GetMethod("Sustituciones",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var consulta = (IQueryable<Documento>)metodo.Invoke(null, [contexto, a])!;
        consulta.Select(d => d.Id).ToQueryString().Should().Contain("\"TenantId\" = @").And.NotContain("\"EstaEliminado\"");
        var sustituciones = consulta.Select(d => new { d.Id, d.SustituidoPorDocumentoId });
        sustituciones.ToQueryString().Should().Contain(".\"TenantId\" = @");
        var enlaces = await sustituciones.ToListAsync();
        var anterior = enlaces.Single(e => e.SustituidoPorDocumentoId == _renovacionDelDeOtro);
        enlaces.Should().ContainSingle(e => e.SustituidoPorDocumentoId == anterior.Id,
            "la cadena debe llegar hasta el generado que se envió a la papelera");
        enlaces.Should().NotContain(e => e.SustituidoPorDocumentoId == otra._renovacionDelDeOtro);
        (await Alcance(contexto, Roles.Cliente).DocumentoLegibleAsync(_renovacionDelDeOtro, contexto, contexto)).Should().BeFalse();
    }

    [Fact]
    public async Task El_portal_ve_la_renovacion_con_firma_externa_y_debe_confirmar_solo_para_esa_copia()
    {
        await using var scope = _arnes.Servicios.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var version = await db.DocumentosGenerados.Where(g => g.DocumentoId == _propio)
            .Select(g => g.PlantillaDocumentoVersionId).SingleAsync();
        db.AddRange(new PlantillaElemento(version, TipoElementoPlantilla.Firma, 1, 0, 0, 10, 10,
            "Firma", obligatorio: true, rolFirmante: RolFirmantePlantilla.ResponsableEmpresa),
            new FirmaEnCampoDocumento(_renovacionDelPropio, Guid.NewGuid(), "Ana", "Usuario", DateTime.UtcNow, null, new string('a', 64)));
        await db.SaveChangesAsync();

        var portal = new ObtenerDocumentoPorIdQueryHandler(db, db, db, db, db, db, Alcance(db, Roles.Cliente));
        var copia = await portal.Handle(new ObtenerDocumentoPorIdQuery(_renovacionDelPropio), default);
        copia!.LecturaDePortal.Should().BeTrue();
        var control = await new ConsultaFirmaPortal(db, db, db, db, _tenantActual).ConsultarAsync(_renovacionDelPropio, default);
        control.RevisionDe(_renovacionDelPropio)!.Mensaje.Should().Contain("externa");
        (await portal.Handle(new ObtenerDocumentoPorIdQuery(_propio), default)).Should().BeNull();
        (await portal.Handle(new ObtenerDocumentoPorIdQuery(_deOtro), default)).Should().BeNull();
        var gestion = new ObtenerDocumentoPorIdQueryHandler(db, db, db, db, db, db, Alcance(db, Roles.Administrador));
        (await gestion.Handle(new ObtenerDocumentoPorIdQuery(_renovacionDelPropio), default))!.LecturaDePortal.Should().BeFalse();
    }

    [Fact]
    public async Task El_portal_no_abre_un_generado_pendiente_pero_gestion_puede_abrirlo_para_firmar()
    {
        await using var scope = _arnes.Servicios.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var version = await db.DocumentosGenerados.Where(g => g.DocumentoId == _propio)
            .Select(g => g.PlantillaDocumentoVersionId).SingleAsync();
        db.PlantillasElemento.Add(new PlantillaElemento(version, TipoElementoPlantilla.Firma, 1, 0, 0, 10, 10,
            "Firma", obligatorio: true, rolFirmante: RolFirmantePlantilla.Trabajador));
        await db.SaveChangesAsync();

        (await Alcance(db, Roles.Cliente).DocumentoLegibleAsync(_propio, db, db)).Should().BeFalse();
        (await Alcance(db, Roles.Cliente).DocumentoLegibleAsync(_renovacionDelPropio, db, db)).Should().BeFalse();
        (await Alcance(db, Roles.Administrador).DocumentoLegibleAsync(_propio, db, db)).Should().BeTrue();
    }

    public async Task DisposeAsync() => await _arnes.DisposeAsync();

    [Theory]
    [InlineData(Roles.Cliente)]
    [InlineData(Roles.Administrador)]
    public async Task La_ficha_y_el_archivo_solo_abren_los_que_puede_leer(string rol)
    {
        await using var scope = _arnes.Servicios.CreateAsyncScope();
        var contexto = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var alcance = Alcance(contexto, rol);
        var handler = new ObtenerDocumentoPorIdQueryHandler(contexto, contexto, contexto, contexto, contexto, contexto, alcance);

        var abiertos = new List<Guid>();
        foreach (var id in Todos)
        {
            if (await handler.Handle(new ObtenerDocumentoPorIdQuery(id), CancellationToken.None) is not null)
                abiertos.Add(id);
        }

        abiertos.Should().BeEquivalentTo(Esperados(rol));
        (await alcance.DocumentosLegiblesAsync(Todos, contexto, contexto)).Should().BeEquivalentTo(Esperados(rol), "lo que cuelga del Documento pasa por la misma puerta");
        (await alcance.DocumentoLegibleAsync(_deOtro, contexto, contexto)).Should().Be(rol != Roles.Cliente);
    }

    [Theory]
    [InlineData(Roles.Cliente)]
    [InlineData(Roles.Administrador)]
    public async Task El_listado_y_el_buscador_no_ofrecen_los_que_no_podria_abrir(string rol)
    {
        await using var scope = _arnes.Servicios.CreateAsyncScope();
        var contexto = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var alcance = Alcance(contexto, rol);

        var listado = await new ObtenerDocumentosQueryHandler(
                contexto, contexto, contexto, contexto, contexto, contexto, contexto, alcance, contexto, contexto)
            .Handle(new ObtenerDocumentosQuery(null, null, null, TamanoPagina: 50), CancellationToken.None);
        var buscador = await new BuscarGlobalQueryHandler(
                contexto, contexto, contexto, contexto, contexto, contexto, contexto, alcance, new MediadorSinEstadoDocumental(),
                PoliticaNotaInternaPruebas.Con("GestorCae"))
            .Handle(new BuscarGlobalQuery("Entrega de normas"), CancellationToken.None);

        listado.Elementos.Select(d => d.Id).Should().BeEquivalentTo(Esperados(rol));
        listado.TotalElementos.Should().Be(Esperados(rol).Length);
        buscador.Documentos.Select(d => d.Id).Should().BeEquivalentTo(rol == Roles.Cliente ? [] : new[] { _deOtroDeLaEmpresa });
    }

    private Guid[] Esperados(string rol) => rol == Roles.Cliente ? LosDelUsuarioDeCliente : Todos;

    private static Guid Plantilla(CaeManagerDbContext contexto, TipoDocumento tipo, FuenteDatoPlantilla fuente, Guid? clienteId = null)
    {
        var plantilla = new PlantillaDocumento(
            OrigenPlantilla.Externa, $"Plantilla {fuente} {clienteId}", AmbitoAplicacion.Trabajador, FormatoOrigenPlantilla.PdfConCampos, tipo.Id, clienteId: clienteId);
        var version = new PlantillaDocumentoVersion(plantilla.Id, 1, "plantilla.pdf", new string('a', 64));
        contexto.AddRange(plantilla, version, new PlantillaElemento(
            version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Dato", fuente));
        return version.Id;
    }

    private AlcanceDatosService Alcance(CaeManagerDbContext contexto, string rol) => new(
        contexto, new CurrentUserServiceFalso(_usuarioId, rol, tenantOrigenId: _tenantActual.TenantId), _tenantActual, new SesionPrivilegiadaAusente());
}
