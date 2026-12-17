/* Submit a source (/submit): POST /api/v1/sources/submit. The submission becomes a quarantined discovery candidate
   for human review; it never becomes a source automatically. */
(function (window, document, $) {
  'use strict';
  var IH = window.IPAHub, ui = IH.ui, el = ui.el;

  function setInvalid(input, invalid) {
    input.classList.toggle('is-invalid', invalid);
    input.setAttribute('aria-invalid', invalid ? 'true' : 'false');
  }

  function validate(f) {
    var url = f.elements.url.value.trim();
    var urlOk = /^https:\/\/[^\s/@]+/i.test(url) && !!ui.safeUrl(url) && url.length <= 2048;
    setInvalid(f.elements.url, !urlOk);
    var rightsOk = f.elements.rightsConfirmed.checked;
    setInvalid(f.elements.rightsConfirmed, !rightsOk);
    if (!urlOk) { f.elements.url.focus(); return false; }
    if (!rightsOk) { f.elements.rightsConfirmed.focus(); return false; }
    return true;
  }

  $(function () {
    var f = document.getElementById('submit-form');
    var $alert = $('#submit-error');
    var btn = document.getElementById('submit-button');

    $(f).on('submit', function (e) {
      e.preventDefault();
      $alert.addClass('d-none').text('');
      if (!validate(f)) return;
      btn.disabled = true;
      $(btn).text('Submitting…');
      IH.api.post('/sources/submit', {
        url: f.elements.url.value.trim(),
        note: f.elements.note.value.trim() || null,
        contact: f.elements.contact.value.trim() || null,
        rightsConfirmed: f.elements.rightsConfirmed.checked
      }).then(function (res) {
        f.reset();
        var $done = $('#submit-result').empty().removeClass('d-none');
        $done.append(
          el('h2', { cls: 'h5', attrs: { tabindex: '-1', id: 'submit-result-title' }, text: 'Thank you, your submission was received' }),
          // Every accepted submission, new or repeated, gets the same answer: the server tells nothing about earlier submissions.
          el('p', { text: 'Received — a person reviews every submission.' }),
          el('p', { cls: 'text-body-secondary small', text: 'Reference #' + res.candidateId }),
          res.message ? el('p', { cls: 'mb-0', text: res.message }) : null
        );
        document.getElementById('submit-result-title').focus();
      }, function (err) {
        $alert.text(ui.errorMessage(err)).removeClass('d-none');
        $alert[0].focus();
      }).then(function () {
        btn.disabled = false;
        $(btn).text('Submit for review');
      });
    });
    $(f).on('input change', 'input', function () {
      if (this.classList.contains('is-invalid')) setInvalid(this, false);
    });
  });
})(window, document, window.jQuery);
