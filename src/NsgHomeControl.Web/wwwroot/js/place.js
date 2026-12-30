// nsgHomeControl – the form of a place: Enter in the search field searches (not saves), a hit fills in name and coordinates.
(function () {
  'use strict';
  var form = document.querySelector('[data-place]');
  if (!form) { return; }
  form.querySelector('[data-search]').addEventListener('keydown', function (e) {
    if (e.key === 'Enter') { e.preventDefault(); form.querySelector('[data-search-go]').click(); }
  });
  form.addEventListener('click', function (e) {
    var hit = e.target.closest('[data-hit]');
    if (!hit) { return; }
    // A name one chose oneself ("Zuhause") stays.
    if (!form.elements.Name.value) { form.elements.Name.value = hit.dataset.name; }
    form.elements.Latitude.value = hit.dataset.latitude;
    form.elements.Longitude.value = hit.dataset.longitude;
    form.querySelectorAll('[data-hit]').forEach(function (h) { h.setAttribute('aria-pressed', String(h === hit)); h.classList.toggle('is-active', h === hit); });
    form.elements.Name.focus();
  });
})();
