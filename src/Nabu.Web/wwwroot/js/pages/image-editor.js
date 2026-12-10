// IMG-01 to IMG-03, IMG-08, PRV-02: the image modal of the editor, on Fabric.js. It edits the layers of a step's
// screenshot (highlight, crop, blur rectangles) in the pixels of the screenshot and never changes the image itself.
// PRV-03 and PRV-07 (ADR 0043): the image it shows already has every blur and redaction drawn in; what the detectors
// found is listed for review, and each area can be kept or removed (never moved: only the server places them).
// IMG-04 to IMG-07 and A11Y-04 (ADR 0055): annotations are drawn with window.nabu.annotations, the same drawing the
// server's renderer does, so the editor shows what readers will get.
// window.nabu.imageEditor.open({ url, width, height, view, maxBlurs, style }) resolves with the new view, or null on cancel.
(function ($) {
  'use strict';

  window.nabu = window.nabu || {};
  const t = window.nabu.t;

  const HIGHLIGHT_COLOUR = '#f97316'; // the colour the server draws (SkiaStepImageRenderer.HighlightColor)
  const PENDING_COLOUR = '#ffc107';
  const KEPT_COLOUR = '#198754';
  const MIN_SIZE = 8;
  const MIN_CROP = 16; // StepView.MinCropSize

  const $modal = $('#image-editor');
  if (!$modal.length) {
    return;
  }

  const modal = bootstrap.Modal.getOrCreateInstance($modal[0]);
  const $highlight = $('#ie-highlight');
  const $crop = $('#ie-crop');
  const $removeBlur = $('#ie-remove-blur');
  const $redactions = $('#ie-redactions');
  const $redactionList = $('#ie-redaction-list');
  const $pendingCount = $('#ie-pending-count');
  let canvas = null;
  let session = null;

  // IMG-04 to IMG-07 (ADR 0055): annotations, drawn by the shared painter.
  const $annotate = $('#ie-annotate');
  const $colours = $('#ie-colours');
  const $size = $('#ie-size');
  const $highContrast = $('#ie-high-contrast');
  const $text = $('#ie-text');
  const $number = $('#ie-number');
  const $removeAnnotation = $('#ie-remove-annotation');
  const measure = document.createElement('canvas').getContext('2d');
  const defaults = { color: null, size: 'Medium', highContrast: false };
  let painter = null;
  let drawing = null;

  /** An annotation on the canvas: Fabric gives it a box to select, move and resize; the painter draws it. */
  class AnnotationObject extends fabric.Rect {
    _render(ctx) {
      // Back from the object's own frame to the image's pixels, and draw the annotation where it is now.
      ctx.save();
      ctx.scale(1 / this.scaleX, 1 / this.scaleY);
      ctx.translate(-(this.left + this.width * this.scaleX / 2), -(this.top + this.height * this.scaleY / 2));
      painter.draw(ctx, liveAnnotation(this), session.width, session.height);
      ctx.restore();
    }
  }

  /** IMG-06: the dimming around every spotlight, over the whole image. */
  class ShadeObject extends fabric.Rect {
    _render(ctx) {
      ctx.save();
      ctx.translate(-session.width / 2, -session.height / 2);
      const spotlights = annotationObjects().map(liveAnnotation).filter(function (a) { return a.kind === 'Spotlight'; });
      painter.drawShade(ctx, spotlights, session.width, session.height);
      ctx.restore();
    }
  }

  function createCanvas() {
    canvas = new fabric.Canvas('ie-canvas', {
      selection: false,
      uniformScaling: false,
      preserveObjectStacking: true,
      fireRightClick: false
    });
    canvas.on('object:moving', function (e) { keepInside(e.target, false); });
    canvas.on('object:scaling', function (e) { updateShade(); });
    canvas.on('object:moving', function () { updateShade(); });
    canvas.on('object:modified', function (e) {
      if (e.target && e.target.kind === 'annotation') {
        e.target.annotation = rounded(liveAnnotation(e.target));
        refresh(e.target);
        return;
      }

      normalise(e.target);
      updateShade();
    });
    // EDT-13 (ADR 0056): the canvas takes the focus when clicked, so the arrow keys can move what is selected.
    canvas.upperCanvasEl.tabIndex = 0;
    canvas.upperCanvasEl.setAttribute('aria-label', t('Screenshot. Tab selects each box and annotation in turn; the arrow keys move the selected one, Alt and the arrow keys resize it, and Delete removes it.'));
    canvas.on('mouse:down', function () { canvas.upperCanvasEl.focus({ preventScroll: true }); });
    canvas.on('mouse:down', startDrawing);
    canvas.on('mouse:move', continueDrawing);
    canvas.on('mouse:up', finishDrawing);
    canvas.on('selection:created', updateButtons);
    canvas.on('selection:updated', updateButtons);
    canvas.on('selection:cleared', updateButtons);
  }

  // ---------------------------------------------------------------- PRV-03: what the detectors found

  function kindName(r) {
    switch (r.kind) {
      case 'Email': return t('Email address');
      case 'Phone': return t('Phone number');
      case 'CardNumber': return t('Card number');
      case 'Iban': return t('IBAN');
      case 'NationalId': return t('National ID number');
      case 'ApiKey': return t('API key or secret');
      case 'Custom': return t('Matches a rule of your workspace');
      default: return t('Blurred area');
    }
  }

  /** A detected area on the canvas: a box that can be selected but not moved, with its number from the list. */
  function makeRedaction(r, number) {
    const colour = r.kept ? KEPT_COLOUR : PENDING_COLOUR;
    const rect = new fabric.Rect({
      kind: 'redaction',
      redactionId: r.id,
      originX: 'left',
      originY: 'top',
      fill: r.kept ? 'rgba(25,135,84,0.10)' : 'rgba(255,193,7,0.14)',
      stroke: colour,
      strokeWidth: stroke(2),
      strokeUniform: true,
      strokeDashArray: r.kept ? null : [stroke(6), stroke(4)],
      hasControls: false,
      lockMovementX: true,
      lockMovementY: true,
      lockScalingX: true,
      lockScalingY: true,
      lockRotation: true,
      hoverCursor: 'pointer',
      borderColor: '#0d6efd',
      objectCaching: false
    });
    place(rect, r.box);
    const label = new fabric.FabricText('\u2009' + number + '\u2009', {
      kind: 'redaction-label',
      redactionId: r.id,
      left: r.box.x,
      top: Math.max(0, r.box.y - stroke(20)),
      fontSize: stroke(15),
      fontFamily: 'system-ui, sans-serif',
      fontWeight: 'bold',
      fill: '#000000',
      backgroundColor: colour,
      selectable: false,
      evented: false,
      objectCaching: false
    });
    return [rect, label];
  }

  /** Draws the detected areas and lists them, in the same order and numbers. */
  function renderRedactions() {
    canvas.getObjects().filter(function (o) { return o.kind === 'redaction' || o.kind === 'redaction-label'; })
      .forEach(function (o) { canvas.remove(o); });
    $redactionList.empty();
    const redactions = session.redactions;
    redactions.forEach(function (r, i) {
      makeRedaction(r, i + 1).forEach(function (o) { canvas.add(o); });
      const $item = $('<li class="list-group-item d-flex flex-wrap align-items-center gap-2 ie-redaction"></li>').attr('data-redaction-id', r.id);
      $('<span class="flex-grow-1"></span>').text(kindName(r)).appendTo($item);
      $('<span class="badge ie-redaction-state"></span>')
        .addClass(r.kept ? 'text-bg-success' : 'text-bg-warning')
        .text(r.kept ? t('Kept') : t('Waiting for review'))
        .appendTo($item);
      if (!r.kept) {
        $('<button type="button" class="btn btn-sm btn-outline-success" data-redaction-action="keep"></button>')
          .text(t('Keep')).attr('aria-label', t('Keep area {0} blurred', i + 1)).appendTo($item);
      }

      $('<button type="button" class="btn btn-sm btn-outline-danger" data-redaction-action="remove"></button>')
        .text(t('Remove')).attr('aria-label', t('Remove area {0}: it is not personal data', i + 1)).appendTo($item);
      $redactionList.append($item);
    });

    const pending = redactions.filter(function (r) { return !r.kept; }).length;
    $redactions.prop('hidden', redactions.length === 0);
    $pendingCount.text(pending === 1 ? t('1 to review') : t('{0} to review', pending)).prop('hidden', pending === 0);
    enable($('#ie-keep-all'), pending > 0);
    canvas.requestRenderAll();
  }

  function setKept(id) {
    session.redactions = session.redactions.map(function (r) { return r.id === id ? $.extend({}, r, { kept: true }) : r; });
    renderRedactions();
  }

  function removeRedaction(id) {
    session.redactions = session.redactions.filter(function (r) { return r.id !== id; });
    renderRedactions();
    $redactionList.find('button').first().trigger('focus');
  }

  /** Selecting an area on the canvas points at it in the list, and the other way round. */
  function markListed(id) {
    $redactionList.children().each(function () {
      $(this).toggleClass('active-redaction', this.getAttribute('data-redaction-id') === id);
    });
  }

  function selectOnCanvas(id) {
    const rect = canvas.getObjects().find(function (o) { return o.kind === 'redaction' && o.redactionId === id; });
    if (rect) {
      canvas.setActiveObject(rect);
      canvas.requestRenderAll();
    }
  }

  /** The stroke width in image pixels that shows as about `px` screen pixels. */
  function stroke(px) {
    return px / session.scale;
  }

  function makeRect(kind, r) {
    const options = {
      kind: kind,
      originX: 'left',
      originY: 'top',
      strokeUniform: true,
      lockRotation: true,
      cornerSize: 12,
      transparentCorners: false,
      cornerColor: '#0d6efd',
      borderColor: '#0d6efd',
      borderScaleFactor: 1.5,
      objectCaching: false
    };
    if (kind === 'highlight') {
      $.extend(options, { fill: 'rgba(249,115,22,0.08)', stroke: HIGHLIGHT_COLOUR, strokeWidth: stroke(3), rx: stroke(4), ry: stroke(4) });
    } else if (kind === 'crop') {
      $.extend(options, { fill: 'rgba(0,0,0,0)', stroke: '#0d6efd', strokeWidth: stroke(2), strokeDashArray: [stroke(8), stroke(5)] });
    } else {
      $.extend(options, { fill: 'rgba(33,37,41,0.55)', stroke: '#ffffff', strokeWidth: stroke(1.5), strokeDashArray: [stroke(5), stroke(4)] });
    }

    const rect = new fabric.Rect(options);
    rect.setControlsVisibility({ mtr: false });
    place(rect, r);
    return rect;
  }

  /** Puts the geometric rectangle (inside the stroke's centre line) at `r`, in image pixels. */
  function place(obj, r) {
    const half = obj.strokeWidth / 2;
    obj.set({ left: r.x - half, top: r.y - half, width: r.width, height: r.height, scaleX: 1, scaleY: 1 });
    obj.setCoords();
  }

  /** The rectangle an object stands for, in whole image pixels. */
  function rectOf(obj) {
    const half = obj.strokeWidth / 2;
    return {
      x: Math.round(obj.left + half),
      y: Math.round(obj.top + half),
      width: Math.round(obj.width * obj.scaleX),
      height: Math.round(obj.height * obj.scaleY)
    };
  }

  function clampRect(r, min) {
    const W = session.width;
    const H = session.height;
    let width = Math.max(min, Math.min(r.width, W));
    let height = Math.max(min, Math.min(r.height, H));
    let x = Math.min(Math.max(0, r.x), W - width);
    let y = Math.min(Math.max(0, r.y), H - height);
    return { x: Math.round(x), y: Math.round(y), width: Math.round(width), height: Math.round(height) };
  }

  function keepInside(obj) {
    if (obj.kind === 'annotation') {
      const width = obj.width * obj.scaleX;
      const height = obj.height * obj.scaleY;
      obj.set({
        left: Math.min(Math.max(0, obj.left), Math.max(0, session.width - width)),
        top: Math.min(Math.max(0, obj.top), Math.max(0, session.height - height))
      });
      return;
    }

    const r = rectOf(obj);
    const clamped = clampRect(r, 1);
    if (clamped.x !== r.x || clamped.y !== r.y) {
      const half = obj.strokeWidth / 2;
      obj.set({ left: clamped.x - half, top: clamped.y - half });
    }
  }

  /** After a move or resize: fold the scale into the size and keep the rectangle on the image. */
  function normalise(obj) {
    if (!obj || !obj.kind || obj.kind === 'annotation' || obj.kind === 'spotlight-shade') {
      return;
    }

    place(obj, clampRect(rectOf(obj), obj.kind === 'crop' ? MIN_CROP : MIN_SIZE));
    canvas.requestRenderAll();
  }

  function objects(kind) {
    return canvas.getObjects().filter(function (o) { return o.kind === kind; });
  }

  function first(kind) {
    return objects(kind)[0] || null;
  }

  /** Darkens everything outside the crop, so it is clear what readers will see. */
  function updateShade() {
    objects('shade').forEach(function (o) { canvas.remove(o); });
    const crop = first('crop');
    if (crop) {
      const W = session.width;
      const H = session.height;
      const c = rectOf(crop);
      const parts = [
        { x: 0, y: 0, width: W, height: Math.max(0, c.y) },
        { x: 0, y: c.y + c.height, width: W, height: Math.max(0, H - c.y - c.height) },
        { x: 0, y: c.y, width: Math.max(0, c.x), height: c.height },
        { x: c.x + c.width, y: c.y, width: Math.max(0, W - c.x - c.width), height: c.height }
      ];
      parts.forEach(function (p) {
        if (p.width > 0 && p.height > 0) {
          const shade = new fabric.Rect({
            kind: 'shade', left: p.x, top: p.y, width: p.width, height: p.height, originX: 'left', originY: 'top',
            fill: 'rgba(0,0,0,0.45)', strokeWidth: 0, selectable: false, evented: false, objectCaching: false
          });
          canvas.add(shade);
          canvas.sendObjectToBack(shade);
        }
      });
    }

    canvas.requestRenderAll();
  }

  /**
   * EDT-13 and A11Y-02: turns a button on or off. A button turned off while it has the focus would drop the focus on
   * the page, out of the dialog, where the image editor's keys no longer reach it; the screenshot takes the focus first.
   */
  function enable($button, on) {
    if (!on && canvas && $button.is(document.activeElement)) {
      canvas.upperCanvasEl.focus({ preventScroll: true });
    }

    $button.prop('disabled', !on);
  }

  function updateButtons() {
    const active = canvas.getActiveObject();
    enable($removeBlur, !!(active && active.kind === 'blur'));
    markListed(active && active.kind === 'redaction' ? active.redactionId : null);
    enable($('#ie-zoom'), !!first('highlight') && $highlight.prop('checked'));
    syncAnnotationControls();
  }

  function centred(widthShare, heightShare, offset) {
    const width = Math.max(MIN_CROP, Math.round(session.width * widthShare));
    const height = Math.max(MIN_CROP, Math.round(session.height * heightShare));
    return clampRect({
      x: Math.round((session.width - width) / 2) + (offset || 0),
      y: Math.round((session.height - height) / 2) + (offset || 0),
      width: width,
      height: height
    }, MIN_SIZE);
  }

  function setHighlightVisible(visible) {
    let highlight = first('highlight');
    if (visible && !highlight) {
      highlight = makeRect('highlight', session.highlight || centred(0.2, 0.08));
      canvas.add(highlight);
    }

    if (highlight) {
      highlight.set({ visible: visible, evented: visible });
      if (!visible && canvas.getActiveObject() === highlight) {
        canvas.discardActiveObject();
      }
    }

    updateButtons();
    canvas.requestRenderAll();
  }

  function setCrop(rect) {
    let crop = first('crop');
    if (!rect) {
      if (crop) {
        canvas.remove(crop);
      }
    } else if (crop) {
      place(crop, rect);
    } else {
      crop = makeRect('crop', rect);
      canvas.add(crop);
      canvas.sendObjectToBack(crop);
    }

    $crop.prop('checked', !!rect);
    updateShade();
  }

  /**
   * IMG-02: crops to the highlight with some room around it, in the shape of the whole screenshot. GEN-05 (ADR 0033)
   * suggests the same crop when a guide is generated: StepView.ZoomToHighlight in Nabu.Core is this rule in C#. They
   * must stay alike, so change both together.
   */
  function zoomToHighlight() {
    const highlight = first('highlight');
    if (!highlight) {
      return;
    }

    const h = rectOf(highlight);
    const padding = Math.max(40, Math.round(Math.max(h.width, h.height) * 0.75));
    let width = h.width + padding * 2;
    let height = h.height + padding * 2;
    const aspect = session.width / session.height;
    if (width / height < aspect) {
      width = height * aspect;
    } else {
      height = width / aspect;
    }

    width = Math.min(width, session.width);
    height = Math.min(height, session.height);
    setCrop(clampRect({ x: h.x + h.width / 2 - width / 2, y: h.y + h.height / 2 - height / 2, width: width, height: height }, MIN_CROP));
  }

  function addBlur() {
    if (objects('blur').length >= session.maxBlurs) {
      window.nabu.toast(t('A screenshot can have at most {0} blurred areas.', session.maxBlurs));
      return;
    }

    const offset = (objects('blur').length % 5) * Math.round(session.width * 0.02);
    const blur = makeRect('blur', centred(0.25, 0.08, offset));
    canvas.add(blur);
    canvas.setActiveObject(blur);
    updateButtons();
    canvas.requestRenderAll();
  }

  function removeBlur() {
    const active = canvas.getActiveObject();
    if (active && active.kind === 'blur') {
      canvas.remove(active);
      canvas.discardActiveObject();
      updateButtons();
      canvas.requestRenderAll();
    }
  }

  // ---------------------------------------------------------------- IMG-04 to IMG-07: annotations (ADR 0055)

  function annotationObjects() {
    return canvas ? objects('annotation') : [];
  }

  function newId() {
    if (window.crypto && window.crypto.randomUUID) {
      return window.crypto.randomUUID();
    }

    return 'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, function (c) {
      const r = Math.random() * 16 | 0;
      return (c === 'x' ? r : (r & 0x3 | 0x8)).toString(16);
    });
  }

  function boundsOf(a) {
    return painter.bounds(measure, a, session.width, session.height);
  }

  /** The annotation moved and resized from the box `from` to the box `to` (text and badges only move). */
  function transform(a, from, to) {
    const sx = from.width > 0 ? to.width / from.width : 1;
    const sy = from.height > 0 ? to.height / from.height : 1;
    const dx = to.x - from.x;
    const dy = to.y - from.y;
    const copy = $.extend({}, a);
    if (a.kind === 'Text') {
      copy.box = $.extend({}, a.box, { x: a.box.x + dx, y: a.box.y + dy });
    } else if (a.kind === 'Badge') {
      copy.points = [{ x: a.points[0].x + dx, y: a.points[0].y + dy }];
    } else if (a.box) {
      copy.box = { x: to.x + (a.box.x - from.x) * sx, y: to.y + (a.box.y - from.y) * sy, width: a.box.width * sx, height: a.box.height * sy };
    } else {
      copy.points = a.points.map(function (p) { return { x: to.x + (p.x - from.x) * sx, y: to.y + (p.y - from.y) * sy }; });
    }

    return copy;
  }

  /** The annotation as the object shows it now, while it is being moved or resized. */
  function liveAnnotation(obj) {
    return transform(obj.annotation, obj.baseBounds, { x: obj.left, y: obj.top, width: obj.width * obj.scaleX, height: obj.height * obj.scaleY });
  }

  /** Whole pixels, on the image (StepView.Normalize clamps the same way). */
  function rounded(a) {
    const r = $.extend({}, a);
    if (a.points) {
      r.points = a.points.map(function (p) {
        return { x: Math.round(Math.min(Math.max(0, p.x), session.width - 1)), y: Math.round(Math.min(Math.max(0, p.y), session.height - 1)) };
      });
    }

    if (a.box) {
      r.box = clampRect({ x: a.box.x, y: a.box.y, width: Math.max(1, a.box.width), height: Math.max(1, a.box.height) }, 1);
    }

    return r;
  }

  /** Fits the object's box to its annotation again (after a change of geometry, text, size…). */
  function refresh(obj) {
    const b = boundsOf(obj.annotation);
    obj.set({ left: b.x, top: b.y, width: b.width, height: b.height, scaleX: 1, scaleY: 1 });
    obj.baseBounds = b;
    obj.setCoords();
    canvas.requestRenderAll();
  }

  /** A handle on one end of an arrow or a line, to point it. */
  function endpoint(index) {
    return new fabric.Control({
      cursorStyle: 'crosshair',
      actionName: 'moveEnd',
      sizeX: 16,
      sizeY: 16,
      positionHandler: function (dim, matrix, obj) {
        const p = liveAnnotation(obj).points[index];
        return fabric.util.transformPoint(new fabric.Point(p.x, p.y), obj.canvas.viewportTransform);
      },
      actionHandler: function (eventData, transformData) {
        const obj = transformData.target;
        const p = obj.canvas.getScenePoint(eventData);
        const points = obj.annotation.points.slice();
        points[index] = { x: p.x, y: p.y };
        obj.annotation = rounded($.extend({}, obj.annotation, { points: points }));
        refresh(obj);
        return true;
      },
      render: function (ctx, left, top) {
        ctx.save();
        ctx.fillStyle = '#ffffff';
        ctx.strokeStyle = '#0d6efd';
        ctx.lineWidth = 2;
        ctx.beginPath();
        ctx.arc(left, top, 6, 0, Math.PI * 2);
        ctx.fill();
        ctx.stroke();
        ctx.restore();
      }
    });
  }

  function makeAnnotation(a) {
    const b = boundsOf(a);
    const fixed = a.kind === 'Text' || a.kind === 'Badge';
    const obj = new AnnotationObject({
      left: b.x,
      top: b.y,
      width: b.width,
      height: b.height,
      originX: 'left',
      originY: 'top',
      fill: '',
      stroke: '',
      strokeWidth: 0,
      lockRotation: true,
      lockScalingFlip: true,
      lockScalingX: fixed,
      lockScalingY: fixed,
      cornerSize: 12,
      transparentCorners: false,
      cornerColor: '#0d6efd',
      borderColor: '#0d6efd',
      borderScaleFactor: 1.5,
      padding: 4,
      objectCaching: false
    });
    obj.kind = 'annotation';
    obj.annotation = a;
    obj.baseBounds = b;
    if (a.kind === 'Arrow' || a.kind === 'Line') {
      obj.controls = { start: endpoint(0), end: endpoint(1) };
    } else if (fixed) {
      obj.hasControls = false;
    } else {
      obj.setControlsVisibility({ mtr: false });
    }

    return obj;
  }

  /** Spotlights are drawn before the other annotations (the server dims first), with their shade under everything. */
  function restack() {
    let shade = first('spotlight-shade');
    if (!shade) {
      shade = new ShadeObject({ left: 0, top: 0, width: session.width, height: session.height, originX: 'left', originY: 'top', selectable: false, evented: false, fill: '', strokeWidth: 0, objectCaching: false });
      shade.kind = 'spotlight-shade';
      canvas.add(shade);
    }

    canvas.moveObjectTo(shade, 0);
    const all = canvas.getObjects();
    const firstAnnotation = all.findIndex(function (o) { return o.kind === 'annotation'; });
    if (firstAnnotation >= 0) {
      annotationObjects().filter(function (o) { return o.annotation.kind === 'Spotlight'; }).forEach(function (o, i) {
        canvas.moveObjectTo(o, firstAnnotation + i);
      });
    }
  }

  function selectedAnnotation() {
    const active = canvas && canvas.getActiveObject();
    return active && active.kind === 'annotation' ? active : null;
  }

  function nextBadgeNumber() {
    const numbers = annotationObjects().map(function (o) { return o.annotation.number || 0; });
    return Math.min(painter.style.maxNumber, Math.max.apply(null, [0].concat(numbers)) + 1);
  }

  function addAnnotation(kind) {
    if (annotationObjects().length >= painter.style.maxAnnotations) {
      window.nabu.toast(t('A screenshot can have at most {0} annotations.', painter.style.maxAnnotations));
      return;
    }

    if (kind === 'Freehand') {
      setDrawing(!drawing);
      return;
    }

    const offset = (annotationObjects().length % 5) * Math.round(session.width * 0.02);
    const cx = Math.round(session.width / 2) + offset;
    const cy = Math.round(session.height / 2) + offset;
    const a = { id: newId(), kind: kind, color: defaults.color, size: defaults.size, highContrast: defaults.highContrast };
    if (kind === 'Rectangle' || kind === 'Ellipse') {
      a.box = centred(0.2, 0.15, offset);
    } else if (kind === 'Spotlight') {
      a.box = centred(0.4, 0.3, offset);
    } else if (kind === 'Arrow' || kind === 'Line') {
      const length = Math.max(40, Math.round(session.width * 0.12));
      a.points = [{ x: cx - length, y: cy + Math.round(length / 2) }, { x: cx, y: cy }];
    } else if (kind === 'Text') {
      a.box = { x: cx, y: cy, width: 1, height: 1 };
      a.text = ($text.val() || '').trim() || t('Text');
    } else if (kind === 'Badge') {
      a.points = [{ x: cx, y: cy }];
      a.number = nextBadgeNumber();
    }

    const obj = makeAnnotation(rounded(a));
    canvas.add(obj);
    restack();
    canvas.setActiveObject(obj);
    updateButtons();
    canvas.requestRenderAll();
    if (kind === 'Text') {
      $text.trigger('focus').trigger('select');
    }
  }

  function removeAnnotation() {
    const obj = selectedAnnotation();
    if (obj) {
      canvas.remove(obj);
      canvas.discardActiveObject();
      updateButtons();
      canvas.requestRenderAll();
    }
  }

  /** IMG-04: freehand drawing, with the pointer, until the stroke is finished. */
  function setDrawing(on) {
    drawing = on ? { points: null, obj: null } : null;
    $annotate.find('[data-annotation="Freehand"]').attr('aria-pressed', on ? 'true' : 'false').toggleClass('active', !!on);
    canvas.skipTargetFind = !!on;
    canvas.defaultCursor = on ? 'crosshair' : 'default';
    if (on) {
      canvas.discardActiveObject();
      canvas.requestRenderAll();
    }
  }

  function scenePoint(opt) {
    const p = opt.scenePoint || canvas.getScenePoint(opt.e);
    return { x: p.x, y: p.y };
  }

  function startDrawing(opt) {
    if (!drawing) {
      return;
    }

    const p = scenePoint(opt);
    drawing.points = [p];
    drawing.obj = makeAnnotation({ id: newId(), kind: 'Freehand', points: [p, p], color: defaults.color, size: defaults.size, highContrast: defaults.highContrast });
    canvas.add(drawing.obj);
    restack();
  }

  function continueDrawing(opt) {
    if (!drawing || !drawing.obj) {
      return;
    }

    const p = scenePoint(opt);
    const last = drawing.points[drawing.points.length - 1];
    if (Math.hypot(p.x - last.x, p.y - last.y) < 2 / session.scale || drawing.points.length >= painter.style.maxPoints) {
      return;
    }

    drawing.points.push(p);
    drawing.obj.annotation = $.extend({}, drawing.obj.annotation, { points: drawing.points.slice() });
    refresh(drawing.obj);
  }

  function finishDrawing() {
    if (!drawing || !drawing.obj) {
      return;
    }

    const obj = drawing.obj;
    const points = simplify(drawing.points, 1);
    setDrawing(false);
    if (points.length < 2) {
      canvas.remove(obj);
    } else {
      obj.annotation = rounded($.extend({}, obj.annotation, { points: points }));
      refresh(obj);
      canvas.setActiveObject(obj);
    }

    updateButtons();
  }

  /**
   * The stroke without the points that change its shape by less than `tolerance` image pixels (Ramer-Douglas-Peucker),
   * so that a step's layers stay small enough to save (Step.ViewJsonMaxLength).
   */
  function simplify(points, tolerance) {
    if (points.length <= 2) {
      return points.slice();
    }

    const keep = points.map(function () { return false; });
    keep[0] = true;
    keep[points.length - 1] = true;
    const spans = [[0, points.length - 1]];
    while (spans.length) {
      const span = spans.pop();
      const a = points[span[0]];
      const b = points[span[1]];
      const dx = b.x - a.x;
      const dy = b.y - a.y;
      const length = Math.hypot(dx, dy);
      let farthest = -1;
      let distance = tolerance;
      for (let i = span[0] + 1; i < span[1]; i++) {
        const p = points[i];
        const d = length === 0 ? Math.hypot(p.x - a.x, p.y - a.y) : Math.abs(dy * (p.x - a.x) - dx * (p.y - a.y)) / length;
        if (d > distance) {
          farthest = i;
          distance = d;
        }
      }

      if (farthest >= 0) {
        keep[farthest] = true;
        spans.push([span[0], farthest], [farthest, span[1]]);
      }
    }

    return points.filter(function (p, i) { return keep[i]; });
  }

  /** IMG-07: the workspace's colours first, then the A11Y-04 high-contrast presets. */
  function renderColours() {
    const names = {
      '#F97316': t('Orange'),
      '#DC2626': t('Red'),
      '#2563EB': t('Blue'),
      '#16A34A': t('Green'),
      '#9333EA': t('Purple'),
      '#111827': t('Black'),
      '#FFFFFF': t('White'),
      '#FFD60A': t('Yellow, high contrast'),
      '#000000': t('Black, high contrast')
    };
    if (painter.style.brandColor) {
      // IMG-07 (ADR 0066): the workspace's colour, first in the palette.
      names[painter.style.brandColor] = t('Brand colour');
    }

    $colours.empty();
    painter.style.palette.concat(painter.style.highContrastPalette).forEach(function (colour, i) {
      const highContrast = i >= painter.style.palette.length;
      $('<button type="button" class="btn btn-sm ie-colour" role="radio" aria-checked="false">')
        .attr({ 'data-color': colour, 'data-high-contrast': highContrast ? 'true' : 'false', title: names[colour] || colour, 'aria-label': names[colour] || colour })
        .css('--ie-colour', colour)
        .appendTo($colours);
    });
  }

  function syncAnnotationControls() {
    if (!painter) {
      return;
    }

    const obj = selectedAnnotation();
    const a = obj ? obj.annotation : null;
    enable($removeAnnotation, !!obj);
    $text.prop('hidden', !(a && a.kind === 'Text'));
    if (a && a.kind === 'Text' && document.activeElement !== $text[0]) {
      $text.val(a.text);
    }

    $number.prop('hidden', !(a && a.kind === 'Badge'));
    if (a && a.kind === 'Badge' && document.activeElement !== $number[0]) {
      $number.val(a.number);
    }

    // A radio group is one stop for Tab, on the chosen colour (or the first); the arrow keys move within it.
    const colour = (a ? a.color : defaults.color || '').toUpperCase();
    const $swatches = $colours.children();
    const chosen = $swatches.filter(function () { return this.getAttribute('data-color') === colour; });
    $swatches.each(function () {
      this.setAttribute('aria-checked', this.getAttribute('data-color') === colour ? 'true' : 'false');
      this.tabIndex = -1;
    });
    (chosen.length ? chosen : $swatches.first()).prop('tabIndex', 0);
    $size.val(a ? a.size : defaults.size);
    $highContrast.prop('checked', a ? !!a.highContrast : defaults.highContrast);
  }

  /** Changes the selected annotation, and what new ones start with. */
  function changeAnnotation(change) {
    ['color', 'size', 'highContrast'].forEach(function (key) {
      if (key in change) {
        defaults[key] = change[key];
      }
    });
    const obj = selectedAnnotation();
    if (obj) {
      obj.annotation = $.extend({}, obj.annotation, change);
      refresh(obj);
    }

    syncAnnotationControls();
  }

  /** The StepView the modal shows now (see Nabu.Core.Guides.StepView). */
  function currentView() {
    const highlight = first('highlight');
    const crop = first('crop');
    return {
      version: 3,
      highlight: highlight ? rectOf(highlight) : (session.highlight || null),
      highlightVisible: !!highlight && $highlight.prop('checked'),
      crop: crop ? rectOf(crop) : null,
      // GEN-05 (ADR 0033, amended): the server keeps generation's suggestion; it is passed on so the card shows it at once.
      suggestedCrop: (session.view && session.view.suggestedCrop) || null,
      blurs: objects('blur').map(rectOf),
      // PRV-03: the server keeps only those it found that are still listed, and keeps those marked kept.
      redactions: session.redactions,
      annotations: annotationObjects().map(function (o) { return rounded(liveAnnotation(o)); })
    };
  }

  function size() {
    const stage = $modal.find('.image-editor-stage')[0];
    const available = Math.max(200, stage.clientWidth);
    const maxHeight = Math.max(240, window.innerHeight * 0.62);
    return Math.min(available / session.width, maxHeight / session.height, 2);
  }

  async function load() {
    if (!canvas) {
      createCanvas();
    }

    canvas.clear();
    session.scale = size();
    canvas.setDimensions({ width: Math.round(session.width * session.scale), height: Math.round(session.height * session.scale) });
    canvas.setZoom(session.scale);

    const image = await fabric.FabricImage.fromURL(session.url);
    image.set({ left: 0, top: 0, originX: 'left', originY: 'top', selectable: false, evented: false });
    image.scaleToWidth(session.width);
    canvas.backgroundImage = image;

    const view = session.view || {};
    session.highlight = view.highlight || null;
    if (view.crop) {
      setCrop(view.crop);
    } else {
      setCrop(null);
    }

    (view.blurs || []).forEach(function (b) { canvas.add(makeRect('blur', b)); });
    session.redactions = (view.redactions || []).map(function (r) { return $.extend({}, r); });
    renderRedactions();
    const visible = !!view.highlight && view.highlightVisible !== false;
    $highlight.prop('checked', visible);
    if (view.highlight) {
      const highlight = makeRect('highlight', view.highlight);
      canvas.add(highlight);
      highlight.set({ visible: visible, evented: visible });
    }

    // ADR 0055: labels and badges are measured in Inter, so it must be loaded before they are placed.
    await painter.ready();
    (view.annotations || []).forEach(function (a) { canvas.add(makeAnnotation(a)); });
    restack();
    updateShade();
    updateButtons();
    canvas.requestRenderAll();
    $modal.attr('data-ready', 'true');
  }

  $highlight.on('change', function () { setHighlightVisible(this.checked); });
  $crop.on('change', function () {
    setCrop(this.checked ? centred(0.8, 0.8) : null);
  });
  $('#ie-zoom').on('click', zoomToHighlight);
  $('#ie-add-blur').on('click', addBlur);
  $removeBlur.on('click', removeBlur);
  $annotate.on('click', '[data-annotation]', function () { addAnnotation(this.getAttribute('data-annotation')); });
  $colours.on('click', '[data-color]', function () {
    const change = { color: this.getAttribute('data-color') };
    if (this.getAttribute('data-high-contrast') === 'true') {
      change.highContrast = true;
    }

    changeAnnotation(change);
  });
  $colours.on('keydown', '[data-color]', function (e) {
    const steps = { ArrowRight: 1, ArrowDown: 1, ArrowLeft: -1, ArrowUp: -1 };
    if (!(e.key in steps)) {
      return;
    }

    e.preventDefault();
    const $swatches = $colours.children();
    const next = $swatches.eq(($swatches.index(this) + steps[e.key] + $swatches.length) % $swatches.length);
    next.trigger('click').trigger('focus');
  });
  $size.on('change', function () { changeAnnotation({ size: this.value }); });
  $highContrast.on('change', function () { changeAnnotation({ highContrast: this.checked }); });
  $text.on('input', function () {
    const text = this.value.trim();
    if (text) {
      changeAnnotation({ text: text.slice(0, painter.style.maxTextLength) });
    }
  });
  $number.on('input', function () {
    const value = parseInt(this.value, 10);
    if (value >= 1 && value <= painter.style.maxNumber) {
      changeAnnotation({ number: value });
    }
  });
  $removeAnnotation.on('click', removeAnnotation);
  $('#ie-keep-all').on('click', function () {
    session.redactions = session.redactions.map(function (r) { return $.extend({}, r, { kept: true }); });
    renderRedactions();
  });
  $redactionList.on('click', '[data-redaction-action]', function () {
    const id = $(this).closest('[data-redaction-id]').attr('data-redaction-id');
    if (this.getAttribute('data-redaction-action') === 'keep') {
      setKept(id);
    } else {
      removeRedaction(id);
    }
  });
  $redactionList.on('mouseenter focusin', '[data-redaction-id]', function () {
    selectOnCanvas(this.getAttribute('data-redaction-id'));
  });
  $('#ie-apply').on('click', function () {
    if (!session) {
      return;
    }

    const done = session.resolve;
    const view = currentView();
    if (painter && JSON.stringify(view).length > painter.style.maxViewLength) {
      window.nabu.toast(t('This screenshot has too many annotations or drawings to save. Remove some, then apply again.'), { variant: 'danger' });
      return;
    }

    session = $.extend(session, { resolve: null });
    modal.hide();
    done(view);
  });

  /**
   * EDT-13, A11Y-02: the arrow keys move the selected box or annotation by a pixel of the screenshot (ten with Shift);
   * with Alt they make it wider or narrower, taller or shorter. Text labels and badges keep their size (the size buttons
   * set it), and detected areas neither move nor change size.
   */
  function nudge(e) {
    const steps = { ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1] };
    const obj = canvas && document.activeElement === canvas.upperCanvasEl ? canvas.getActiveObject() : null;
    if (!steps[e.key] || !obj || drawing || e.ctrlKey || e.metaKey) {
      return;
    }

    e.preventDefault();
    const distance = e.shiftKey ? 10 : 1;
    const dx = steps[e.key][0] * distance;
    const dy = steps[e.key][1] * distance;
    if (e.altKey) {
      const width = obj.width * obj.scaleX;
      const height = obj.height * obj.scaleY;
      obj.set({
        scaleX: obj.lockScalingX || !dx || !obj.width ? obj.scaleX : Math.max(1, width + dx) / obj.width,
        scaleY: obj.lockScalingY || !dy || !obj.height ? obj.scaleY : Math.max(1, height + dy) / obj.height
      });
      obj.setCoords();
      canvas.fire('object:scaling', { target: obj });
    } else {
      obj.set({
        left: obj.left + (obj.lockMovementX ? 0 : dx),
        top: obj.top + (obj.lockMovementY ? 0 : dy)
      });
      obj.setCoords();
      canvas.fire('object:moving', { target: obj });
    }

    canvas.fire('object:modified', { target: obj });
    canvas.requestRenderAll();
  }

  /** A11Y-02: what can be selected on the screenshot, in the order Tab goes through it. */
  function selectableObjects() {
    return canvas.getObjects().filter(function (o) { return o.selectable !== false && o.evented !== false && o.visible !== false; });
  }

  /** A11Y-02: the name of a selected box or annotation, as a screen reader announces it. */
  function objectName(obj) {
    switch (obj.kind) {
      case 'highlight': return t('Highlight');
      case 'crop': return t('Crop');
      case 'blur': return t('Blur');
      case 'redaction': {
        const r = session.redactions.find(function (x) { return x.id === obj.redactionId; });
        return r ? kindName(r) : t('Blurred area');
      }
      case 'annotation':
        switch (obj.annotation.kind) {
          case 'Arrow': return t('Arrow');
          case 'Rectangle': return t('Rectangle');
          case 'Ellipse': return t('Ellipse');
          case 'Line': return t('Line');
          case 'Freehand': return t('Freehand drawing');
          case 'Text': return t('Text label: {0}', obj.annotation.text || '');
          case 'Badge': return t('Numbered badge {0}', obj.annotation.number);
          case 'Spotlight': return t('Spotlight');
          default: return t('Annotation');
        }
      default: return t('Annotation');
    }
  }

  // A11Y-02: a polite live region, there from the start, since screen readers may miss one made as it speaks.
  const $announcer = $('<div class="visually-hidden" role="status" aria-live="polite" aria-atomic="true" id="ie-announcer"></div>')
    .appendTo($modal.find('.modal-body'));

  /** A11Y-02: says what the keyboard selected. */
  function announce(text) {
    $announcer.text('');
    setTimeout(function () { $announcer.text(text); }, 50);
  }

  /**
   * A11Y-02: on the screenshot, Tab and Shift+Tab select each box and annotation in turn; past the last (or before the
   * first) the selection is cleared and the focus moves on as usual, so the keyboard is never trapped.
   */
  function cycle(e) {
    if (e.key !== 'Tab' || !canvas || document.activeElement !== canvas.upperCanvasEl || drawing || e.altKey || e.ctrlKey || e.metaKey) {
      return;
    }

    const all = selectableObjects();
    const current = all.indexOf(canvas.getActiveObject());
    const next = current < 0 ? (e.shiftKey ? all.length - 1 : 0) : current + (e.shiftKey ? -1 : 1);
    if (next < 0 || next >= all.length) {
      canvas.discardActiveObject();
      canvas.requestRenderAll();
      return;
    }

    e.preventDefault();
    canvas.setActiveObject(all[next]);
    canvas.requestRenderAll();
    announce(t('Selected: {0} ({1} of {2})', objectName(all[next]), next + 1, all.length));
  }

  /**
   * EDT-13: one key for each tool, as its button does: an annotation (added in the middle and selected, so the arrow
   * keys place it), a blur, or the highlight and crop switches. Not while typing in a box, nor with a modifier.
   */
  const toolKeys = { a: 'Arrow', r: 'Rectangle', o: 'Ellipse', l: 'Line', p: 'Freehand', t: 'Text', n: 'Badge', s: 'Spotlight' };

  function toolKey(e) {
    if (e.defaultPrevented || e.isComposing || e.ctrlKey || e.metaKey || e.altKey || e.shiftKey || !canvas
      || $(e.target).is('input:not([type="checkbox"]), textarea, select, [contenteditable]')) {
      return;
    }

    const key = e.key.length === 1 ? e.key.toLowerCase() : '';
    if (toolKeys[key]) {
      e.preventDefault();
      addAnnotation(toolKeys[key]);
    } else if (key === 'b') {
      e.preventDefault();
      addBlur();
    } else if (key === 'h' || key === 'c') {
      e.preventDefault();
      (key === 'h' ? $highlight : $crop).trigger('click');
    }
  }

  $modal.on('keydown', function (e) {
    if ((e.key === 'Delete' || e.key === 'Backspace') && !$(e.target).is('input, textarea, [contenteditable]')) {
      removeBlur();
      removeAnnotation();
    }

    toolKey(e);
    nudge(e);
    cycle(e);
  });

  // EDT-13: Esc while drawing stops drawing and leaves the editor open with its changes. Bootstrap closes the modal on
  // Esc from a listener on the modal itself, added before this one, so the key is taken on its way in (capture), before
  // that listener hears it. Otherwise Esc closes the editor, as Cancel does.
  $modal[0].addEventListener('keydown', function (e) {
    if (e.key === 'Escape' && drawing) {
      e.preventDefault();
      e.stopImmediatePropagation();
      setDrawing(false);
    }
  }, true);

  $modal.on('shown.bs.modal', function () {
    load().catch(function () {
      window.nabu.toast(t('The image could not be loaded. Close the editor and try again.'), { variant: 'danger' });
    });
  });

  $modal.on('hidden.bs.modal', function () {
    $modal.removeAttr('data-ready');
    if (drawing && canvas) {
      setDrawing(false);
    }

    if (session && session.resolve) {
      session.resolve(null);
    }

    session = null;
    if (canvas) {
      canvas.discardActiveObject();
      canvas.clear();
    }
  });

  window.nabu.imageEditor = {
    /** Opens the modal for one screenshot; resolves with the new view, or null when cancelled. */
    open: function (options) {
      return new Promise(function (resolve) {
        session = {
          url: options.url,
          width: options.width,
          height: options.height,
          view: options.view,
          maxBlurs: options.maxBlurs || 50,
          redactions: [],
          resolve: resolve
        };
        painter = window.nabu.annotations.create(options.style);
        defaults.color = defaults.color || options.style.defaultColor;
        renderColours();
        modal.show();
      });
    }
  };
})(jQuery);
