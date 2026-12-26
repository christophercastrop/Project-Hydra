using CaeManager.Application.Documentos.Commands.RenovarDocumento;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Notificaciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Trabajadores.Deteccion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Trabajadores;

/// <summary>
/// Al renovar un listado de personal, el nuevo se analiza solo y nadie se queda sin saber que había propuestas sin resolver
/// (Chris, 2026-12-26).
/// </summary>
public class RelevoDeteccionTrabajadoresServiceTests
{
    private static readonly Guid QuienRenueva = Guid.NewGuid();
    private static readonly Guid Gestor = Guid.NewGuid();

    private readonly MundoAcreditaciones _mundo = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly CaminosDeAltaAcreditacionesTests.ColaAnalisisEnMemoria _cola = new();
    private readonly NotificacionUsuarioRepositorioFalso _avisos = new();

    [Fact]
    public async Task Renovar_un_listado_de_personal_encola_el_analisis_del_nuevo()
    {
        var (anterior, _) = Listado();

        var nuevoId = await RenovarAsync(anterior, "renovado.pdf");

        nuevoId.Should().NotBe(anterior.Id);
        var trabajo = _cola.Trabajos.Should().ContainSingle().Subject;
        trabajo.Tipo.Should().Be(TipoAnalisisDocumento.DeteccionTrabajadores);
        trabajo.DocumentoId.Should().Be(nuevoId);
        trabajo.UsuarioSolicitanteId.Should().Be(QuienRenueva);
        _avisos.Notificaciones.Should().BeEmpty("el anterior no tenía propuestas sin resolver");
    }

    [Fact]
    public async Task Corregir_las_fechas_del_mismo_archivo_no_lo_analiza_ni_avisa()
    {
        var (anterior, _) = Listado();
        Propuestas(anterior, 1);

        await RenovarAsync(anterior, archivo: null);

        _cola.Trabajos.Should().BeEmpty();
        _avisos.Notificaciones.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Sin_la_lectura_o_la_deteccion_activas_no_se_analiza_y_el_aviso_lo_dice(bool lectura, bool deteccion)
    {
        var (anterior, tipo) = Listado();
        tipo.EstablecerLecturaIaActiva(lectura);
        tipo.EstablecerDeteccionTrabajadoresActiva(deteccion);
        Propuestas(anterior, 1);

        await RenovarAsync(anterior, "renovado.pdf");

        _cola.Trabajos.Should().BeEmpty();
        _avisos.Notificaciones.Should().NotBeEmpty().And.OnlyContain(a => a.Mensaje.Contains("El nuevo no se analiza"));
    }

    [Fact]
    public async Task Las_propuestas_sin_resolver_del_anterior_se_avisan_a_quien_renueva_y_a_los_Gestores_CAE()
    {
        var (anterior, _) = Listado();
        Propuestas(anterior, 2);
        var resuelta = DeteccionTrabajador.Nuevo(anterior.Id, anterior.EmpresaId!.Value, "Ya", "Decidida", "77189989B");
        resuelta.Resolver("Descartado");
        _trabajadores.ListaDeteccionesTrabajador.Add(resuelta);
        _trabajadores.ListaDeteccionesTrabajador.Add(
            DeteccionTrabajador.Nuevo(Guid.NewGuid(), anterior.EmpresaId.Value, "De", "Otro documento", "12345678Z"));

        await RenovarAsync(anterior, "renovado.pdf");

        _avisos.Notificaciones.Select(a => a.UsuarioDestinatarioId).Should().BeEquivalentTo([Gestor, QuienRenueva]);
        _avisos.Notificaciones.Should().OnlyContain(a =>
            a.Mensaje.Contains("2 propuesta(s)") && a.Mensaje.Contains("Se ha pedido analizar el nuevo")
            && a.UrlAccion == $"/empresas/{anterior.EmpresaId}/deteccion-trabajadores");
    }

    [Fact]
    public async Task Si_quien_renueva_es_el_Gestor_CAE_recibe_un_solo_aviso()
    {
        var (anterior, _) = Listado();
        Propuestas(anterior, 1);

        await RenovarAsync(anterior, "renovado.pdf", Gestor);

        _avisos.Notificaciones.Should().ContainSingle().Which.UsuarioDestinatarioId.Should().Be(Gestor);
    }

    private (Documento Documento, TipoDocumento Tipo) Listado()
    {
        var tipo = _mundo.Tipo(RequisitoDocumental.No, AmbitoAplicacion.Empresa, "Listado de personal");
        tipo.EstablecerLecturaIaActiva(true);
        tipo.EstablecerDeteccionTrabajadoresActiva(true);
        var documento = _mundo.DocumentoDeEmpresa(tipo);
        // Dos Clientes empresariales del mismo Gestor CAE: un aviso, no dos.
        foreach (var cif in new[] { "B10380186", "B12345674" })
        {
            var cliente = Empresa.CrearComoCliente("Cliente", cif, esCritico: false, notas: null, Gestor);
            _empresas.ListaEmpresas.Add(cliente);
            _empresas.ListaRelacionesEmpresariales.Add(RelacionEmpresarial.Crear(documento.EmpresaId!.Value, cliente.Id, DateTime.UtcNow));
        }

        return (documento, tipo);
    }

    private void Propuestas(Documento documento, int cuantas) => _trabajadores.ListaDeteccionesTrabajador.AddRange(
        Enumerable.Range(0, cuantas).Select(_ => DeteccionTrabajador.Ausente(
            documento.Id, documento.EmpresaId!.Value, Guid.NewGuid(), "Ana", "Gómez", "12345678Z")));

    private async Task<Guid> RenovarAsync(Documento documento, string? archivo, Guid? usuarioId = null)
    {
        var usuario = new CurrentUserServiceFalso(usuarioId ?? QuienRenueva);
        var documentos = new DocumentoRepositorioFalso();
        documentos.Documentos.Add(documento);
        var resultado = await new RenovarDocumentoCommandHandler(
                documentos, _mundo.TiposDocumentoContexto, new AlcanceDatosServiceFalso(), new ProyectosQueryContextFalso(),
                _cola, usuario, _mundo.Acreditaciones, _mundo.Servicio(), new SerializacionAltasAcreditacionEmpresaFalsa(),
                new PublisherFalso(), new UnitOfWorkFalso(), new VerificadorArchivoAlmacenadoPermisivo(), _mundo.GestionAutomatica(),
                new ActorAuditoriaFijoFalso(),
                new RelevoDeteccionTrabajadoresService(_trabajadores, _empresas, _cola, _avisos, usuario))
            .Handle(new RenovarDocumentoCommand(documento.Id, DiaDeNegocio.Hoy(), null, archivo, null, NoCaduca: true), CancellationToken.None);
        resultado.EsExitoso.Should().BeTrue();
        return resultado.Valor;
    }
}
