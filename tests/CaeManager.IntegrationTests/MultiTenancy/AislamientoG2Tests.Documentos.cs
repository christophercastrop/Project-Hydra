using CaeManager.Application.Documentos.Commands.EliminarDocumento;
using CaeManager.Application.Documentos.Commands.EliminarDocumentos;
using CaeManager.Application.Documentos.DocumentacionBase;
using CaeManager.Application.Documentos.Queries.ObtenerAcreditacionesDelDocumento;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentacionBaseTrabajadores;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Application.Documentos.Queries.ObtenerEmpresasConSelloGuardado;
using CaeManager.Application.Documentos.Queries.ObtenerFirmasEnCampoDocumento;
using CaeManager.Application.Documentos.Queries.ObtenerSelloEmpresa;
using CaeManager.Application.Documentos.Queries.ObtenerValidacionOficialDocumento;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Xunit;

namespace CaeManager.IntegrationTests.MultiTenancy;

public partial class AislamientoG2Tests
{
    [Fact]
    public Task La_baja_de_un_documento_exige_que_pertenezca_al_Tenant_de_la_sesion() =>
        ComprobarEscrituraAsync(d => d.Entrega,
            (s, d) => new EliminarDocumentoCommandHandler(new DocumentoRepository(s.Db), s.Alcance, s.Db, s.Db, s.Usuario)
                .Handle(new EliminarDocumentoCommand(d.Entrega.Id), default),
            "Documento.NoEncontrado", doc => doc.EstaEliminado.Should().BeTrue());

    [Fact]
    public async Task Un_lote_mixto_solo_da_de_baja_el_documento_propio()
    {
        await using var s = Abrir(_propios);
        await ComprobarRlsAsync(s, d => d.Entrega);
        var handler = new EliminarDocumentosCommandHandler(new DocumentoRepository(s.Db), s.Alcance, s.Db, s.Db, s.Usuario);
        var resultado = await handler.Handle(new EliminarDocumentosCommand([_ajenos.Entrega.Id, _propios.Entrega.Id]), default);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.IdsEliminados.Should().Equal(_propios.Entrega.Id);
        resultado.Valor.Errores.Should().ContainSingle().Which.Should().Contain(_ajenos.Entrega.Id.ToString());
        (await ReleerAsync(_propios, d => d.Entrega)).EstaEliminado.Should().BeTrue();
        (await ReleerAsync(_ajenos, d => d.Entrega)).EstaEliminado.Should().BeFalse();
    }

    [Fact]
    public async Task El_detalle_y_las_acreditaciones_solo_se_leen_en_el_Tenant_propietario()
    {
        await using var s = Abrir(_propios);
        await ComprobarRlsAsync(s, d => d.Documento);
        var detalle = new ObtenerDocumentoPorIdQueryHandler(s.Db, s.Db, s.Db, s.Db, s.Db, s.Db, s.Alcance);
        var acreditaciones = new ObtenerAcreditacionesDelDocumentoQueryHandler(
            s.Db, s.Db, s.Db, s.Db, s.Db, s.Db, s.Alcance, s.Usuario);

        var propio = await detalle.Handle(new ObtenerDocumentoPorIdQuery(_propios.Documento.Id), default);
        propio!.Id.Should().Be(_propios.Documento.Id);
        (await detalle.Handle(new ObtenerDocumentoPorIdQuery(_ajenos.Documento.Id), default)).Should().BeNull();
        (await acreditaciones.Handle(new ObtenerAcreditacionesDelDocumentoQuery(_propios.Documento.Id), default))
            .Should().NotBeNull();
        (await acreditaciones.Handle(new ObtenerAcreditacionesDelDocumentoQuery(_ajenos.Documento.Id), default))
            .Should().BeNull();
    }

    [Fact]
    public async Task El_NIF_de_la_firma_digital_y_la_firma_en_campo_solo_se_leen_en_el_Tenant_propietario()
    {
        await using var s = Abrir(_propios);
        await ComprobarRlsAsync(s, d => d.Documento);
        var oficial = new ObtenerValidacionOficialDocumentoQueryHandler(s.Db, s.Db, s.Alcance, new SinSeleccion());
        var campo = new ObtenerFirmasEnCampoDocumentoQueryHandler(s.Db, s.Db, s.Alcance);

        var propia = await oficial.Handle(new ObtenerValidacionOficialDocumentoQuery(_propios.Documento.Id), default);
        propia!.Firmas.Should().ContainSingle().Which.FirmanteNif.Should().Be(_propios.Nif);
        (await oficial.Handle(new ObtenerValidacionOficialDocumentoQuery(_ajenos.Documento.Id), default)).Should().BeNull();

        var firmas = await campo.Handle(new ObtenerFirmasEnCampoDocumentoQuery(_propios.Documento.Id), default);
        firmas.Should().ContainSingle().Which.FirmanteNombre.Should().Be("Norte");
        (await campo.Handle(new ObtenerFirmasEnCampoDocumentoQuery(_ajenos.Documento.Id), default)).Should().BeEmpty();
    }

    [Fact]
    public async Task El_sello_y_su_selector_solo_muestran_la_Empresa_del_Tenant_de_la_sesion()
    {
        await using var s = Abrir(_propios);
        await ComprobarRlsAsync(s, d => d.Empresa);
        var sello = new ObtenerSelloEmpresaQueryHandler(s.Db, s.Alcance);
        var selector = new ObtenerEmpresasConSelloGuardadoQueryHandler(s.Db, s.Db, s.Alcance);

        var propio = await sello.Handle(new ObtenerSelloEmpresaQuery(_propios.Empresa.Id), default);
        propio!.ImagenUrl.Should().Be(_propios.Sello);
        (await sello.Handle(new ObtenerSelloEmpresaQuery(_ajenos.Empresa.Id), default)).Should().BeNull();
        var empresas = await selector.Handle(new ObtenerEmpresasConSelloGuardadoQuery(), default);
        empresas.Select(e => e.EmpresaId).Should().Equal(_propios.Empresa.Id);
    }

    [Fact]
    public async Task La_documentacion_base_de_un_lote_mixto_solo_incluye_al_Trabajador_propio()
    {
        await using var s = Abrir(_propios);
        await ComprobarRlsAsync(s, d => d.Entrega);
        var handler = new ObtenerDocumentacionBaseTrabajadoresQueryHandler(s.Db, s.Db, s.Db, s.Alcance);
        var inexistente = Guid.NewGuid();
        var docs = await handler.Handle(new ObtenerDocumentacionBaseTrabajadoresQuery(
            [_propios.Trabajador.Id, _ajenos.Trabajador.Id, inexistente]), default);

        docs[_propios.Trabajador.Id].Indicadores.Single(i => i.Tipo == TipoDocumentoBase.EntregaEpi)
            .Estado.Should().Be(EstadoIndicadorBase.Vigente);
        // Con alcance de todo el Tenant se devuelve una ficha por Id pedido. La del Trabajador de otro Tenant va vacía y no se
        // distingue de la de un Id que no existe; en su Tenant, el mismo documento sí consta.
        docs[_ajenos.Trabajador.Id].Should().BeEquivalentTo(docs[inexistente]);
        docs[_ajenos.Trabajador.Id].Indicadores.Should().OnlyContain(i => i.Estado == EstadoIndicadorBase.Falta);
        await using var otra = Abrir(_ajenos);
        var enSuTenant = await new ObtenerDocumentacionBaseTrabajadoresQueryHandler(otra.Db, otra.Db, otra.Db, otra.Alcance)
            .Handle(new ObtenerDocumentacionBaseTrabajadoresQuery([_ajenos.Trabajador.Id]), default);
        enSuTenant[_ajenos.Trabajador.Id].Indicadores.Single(i => i.Tipo == TipoDocumentoBase.EntregaEpi)
            .Estado.Should().Be(EstadoIndicadorBase.Vigente);
    }
}
