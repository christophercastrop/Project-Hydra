// El mismo control puede recibir otro texto sin que cambie su altura (dos líneas).
// Se observa también el contenido. Al expandirlo se conserva «Ver menos».
class CriterioValidacion extends HTMLElement {
    connectedCallback() {
        const medir = () => {
            const texto = this.querySelector('.vd-recortado');
            this.toggleAttribute('data-cabe', !!texto && texto.clientHeight > 0 && texto.scrollHeight <= texto.clientHeight);
        };
        this.tamano = new ResizeObserver(medir);
        this.tamano.observe(this);
        this.contenido = new MutationObserver(medir);
        this.contenido.observe(this, { childList: true, subtree: true, characterData: true, attributes: true, attributeFilter: ['class'] });
        medir();
    }

    disconnectedCallback() {
        this.tamano.disconnect();
        this.contenido.disconnect();
    }
}

customElements.define('vd-criterio', CriterioValidacion);
