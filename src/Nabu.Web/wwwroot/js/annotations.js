// IMG-04 to IMG-07 and A11Y-04 (ADR 0055): draws a step's annotations on a canvas exactly as the server's renderer
// (Nabu.Infrastructure.Imaging.AnnotationPainter) does, with the numbers the server sends (AnnotationStyle), so what
// an editor sees is what readers get. Chromium's canvas is Skia, as the server's renderer is. Change both together.
(function () {
  'use strict';

  window.nabu = window.nabu || {};

  function luminance(color) {
    function channel(start) {
      const value = parseInt(color.substr(start, 2), 16) / 255;
      return value <= 0.03928 ? value / 12.92 : Math.pow((value + 0.055) / 1.055, 2.4);
    }

    return 0.2126 * channel(1) + 0.7152 * channel(3) + 0.0722 * channel(5);
  }

  function isColor(value) {
    return typeof value === 'string' && /^#[0-9A-Fa-f]{6}$/.test(value);
  }

  /** AnnotationStyle.TextOn: white or near-black, whichever contrasts more with the colour. */
  function textOn(color) {
    if (!isColor(color)) {
      return '#FFFFFF';
    }

    const background = luminance(color);
    const onWhite = 1.05 / (background + 0.05);
    const onDark = (background + 0.05) / (luminance('#111827') + 0.05);
    return onDark > onWhite ? '#111827' : '#FFFFFF';
  }

  /** AnnotationStyle.HaloOf: black around light colours, white around dark ones. */
  function haloOf(color) {
    return textOn(color) === '#FFFFFF' ? '#FFFFFF' : '#000000';
  }

  function create(style) {
    function unit(width, height) {
      return Math.max(style.unitMinimum, Math.min(width, height) / style.unitDivisor);
    }

    function strokeOf(a, u) {
      return u * style.strokeScale[a.size || 'Medium'];
    }

    function font(size) {
      return '700 ' + size + 'px ' + style.fontFamily + ', sans-serif';
    }

    function metrics(ctx, size) {
      ctx.font = font(size);
      const m = ctx.measureText('Hg');
      return { ascent: m.fontBoundingBoxAscent, descent: m.fontBoundingBoxDescent };
    }

    function strokePath(ctx, a, width, draw) {
      if (a.highContrast) {
        ctx.save();
        ctx.strokeStyle = haloOf(a.color);
        ctx.lineWidth = width * (1 + 2 * style.haloWidth);
        ctx.lineCap = 'round';
        ctx.lineJoin = 'round';
        draw();
        ctx.stroke();
        ctx.restore();
      }

      ctx.save();
      ctx.strokeStyle = a.color;
      ctx.lineWidth = width;
      ctx.lineCap = 'round';
      ctx.lineJoin = 'round';
      draw();
      ctx.stroke();
      ctx.restore();
    }

    /** The label a text annotation draws: its box, lines and font size (AnnotationPainter.DrawLabel). */
    function label(ctx, a, u, imageWidth) {
      const size = u * style.fontScale[a.size || 'Medium'];
      const lines = (a.text || '').split('\n');
      const padding = u * style.labelPadding;
      const lineHeight = size * style.lineHeight;
      ctx.font = font(size);
      const textWidth = Math.max.apply(null, lines.map(function (line) { return ctx.measureText(line).width; }));
      const width = textWidth + 2 * padding;
      const height = lines.length * lineHeight + 2 * padding;
      const left = Math.max(0, Math.min(a.box.x, imageWidth - width));
      return { left: left, top: a.box.y, width: width, height: height, size: size, lines: lines, padding: padding, lineHeight: lineHeight };
    }

    function drawLabel(ctx, a, u, imageWidth) {
      const l = label(ctx, a, u, imageWidth);
      const radius = u * style.labelRadius;
      if (a.highContrast) {
        ctx.save();
        ctx.strokeStyle = haloOf(a.color);
        ctx.lineWidth = u * (1 + 2 * style.haloWidth);
        ctx.beginPath();
        ctx.roundRect(l.left, l.top, l.width, l.height, radius);
        ctx.stroke();
        ctx.restore();
      }

      ctx.save();
      ctx.fillStyle = a.color;
      ctx.beginPath();
      ctx.roundRect(l.left, l.top, l.width, l.height, radius);
      ctx.fill();
      const m = metrics(ctx, l.size);
      ctx.fillStyle = textOn(a.color);
      ctx.textAlign = 'left';
      ctx.textBaseline = 'alphabetic';
      l.lines.forEach(function (line, i) {
        const baseline = l.top + l.padding + i * l.lineHeight + (l.lineHeight - (m.ascent + m.descent)) / 2 + m.ascent;
        ctx.fillText(line, l.left + l.padding, baseline);
      });
      ctx.restore();
    }

    function drawBadge(ctx, a, u) {
      const centre = a.points[0];
      const radius = u * style.badgeScale[a.size || 'Medium'] / 2;
      ctx.save();
      if (a.highContrast) {
        ctx.fillStyle = haloOf(a.color);
        ctx.beginPath();
        ctx.arc(centre.x, centre.y, radius + u * style.haloWidth, 0, Math.PI * 2);
        ctx.fill();
      }

      ctx.fillStyle = a.color;
      ctx.beginPath();
      ctx.arc(centre.x, centre.y, radius, 0, Math.PI * 2);
      ctx.fill();
      const text = String(a.number);
      const size = radius * (text.length > 2 ? 0.8 : 1.1);
      const m = metrics(ctx, size);
      ctx.fillStyle = textOn(a.color);
      ctx.textAlign = 'center';
      ctx.textBaseline = 'alphabetic';
      ctx.fillText(text, centre.x, centre.y + (m.ascent - m.descent) / 2);
      ctx.restore();
    }

    function drawArrow(ctx, a, width) {
      const tail = a.points[0];
      const tip = a.points[1];
      const dx = tip.x - tail.x;
      const dy = tip.y - tail.y;
      const length = Math.sqrt(dx * dx + dy * dy);
      if (length < 1) {
        return;
      }

      const head = Math.min(width * style.arrowHeadLength, length * 0.6);
      const half = head * (style.arrowHeadHalfWidth / style.arrowHeadLength);
      const ux = dx / length;
      const uy = dy / length;
      const baseX = tip.x - ux * head;
      const baseY = tip.y - uy * head;
      const shaftX = baseX + ux * Math.min(head * 0.5, width);
      const shaftY = baseY + uy * Math.min(head * 0.5, width);
      function headPath() {
        ctx.beginPath();
        ctx.moveTo(tip.x, tip.y);
        ctx.lineTo(baseX - uy * half, baseY + ux * half);
        ctx.lineTo(baseX + uy * half, baseY - ux * half);
        ctx.closePath();
      }

      if (a.highContrast) {
        ctx.save();
        ctx.strokeStyle = haloOf(a.color);
        ctx.lineWidth = width * (1 + 2 * style.haloWidth);
        ctx.lineCap = 'round';
        ctx.lineJoin = 'round';
        ctx.beginPath();
        ctx.moveTo(tail.x, tail.y);
        ctx.lineTo(shaftX, shaftY);
        ctx.stroke();
        headPath();
        ctx.stroke();
        ctx.restore();
      }

      ctx.save();
      ctx.strokeStyle = a.color;
      ctx.lineWidth = width;
      ctx.lineCap = 'round';
      ctx.beginPath();
      ctx.moveTo(tail.x, tail.y);
      ctx.lineTo(shaftX, shaftY);
      ctx.stroke();
      ctx.fillStyle = a.color;
      ctx.lineWidth = Math.max(1, width / 3);
      ctx.lineJoin = 'round';
      headPath();
      ctx.fill();
      ctx.stroke();
      ctx.restore();
    }

    /** Draws one annotation (not the dimming of a spotlight, which drawShade does for all of them). */
    function draw(ctx, a, imageWidth, imageHeight) {
      const u = unit(imageWidth, imageHeight);
      const width = strokeOf(a, u);
      switch (a.kind) {
        case 'Rectangle':
          strokePath(ctx, a, width, function () { ctx.beginPath(); ctx.roundRect(a.box.x, a.box.y, a.box.width, a.box.height, width); });
          break;
        case 'Ellipse':
          strokePath(ctx, a, width, function () {
            ctx.beginPath();
            ctx.ellipse(a.box.x + a.box.width / 2, a.box.y + a.box.height / 2, a.box.width / 2, a.box.height / 2, 0, 0, Math.PI * 2);
          });
          break;
        case 'Spotlight':
          strokePath(ctx, a, u * style.strokeScale.Small, function () { ctx.beginPath(); ctx.rect(a.box.x, a.box.y, a.box.width, a.box.height); });
          break;
        case 'Line':
          strokePath(ctx, a, width, function () { ctx.beginPath(); ctx.moveTo(a.points[0].x, a.points[0].y); ctx.lineTo(a.points[1].x, a.points[1].y); });
          break;
        case 'Freehand':
          strokePath(ctx, a, width, function () {
            ctx.beginPath();
            ctx.moveTo(a.points[0].x, a.points[0].y);
            for (let i = 1; i < a.points.length; i++) {
              ctx.lineTo(a.points[i].x, a.points[i].y);
            }
          });
          break;
        case 'Arrow':
          drawArrow(ctx, a, width);
          break;
        case 'Text':
          drawLabel(ctx, a, u, imageWidth);
          break;
        case 'Badge':
          drawBadge(ctx, a, u);
          break;
      }
    }

    /** IMG-06: everything outside every spotlight darkened, on a canvas of the image's size. */
    function drawShade(ctx, spotlights, imageWidth, imageHeight) {
      if (!spotlights.length) {
        return;
      }

      const off = document.createElement('canvas');
      off.width = imageWidth;
      off.height = imageHeight;
      const o = off.getContext('2d');
      o.fillStyle = 'rgba(0,0,0,' + style.spotlightDim + ')';
      o.fillRect(0, 0, imageWidth, imageHeight);
      spotlights.forEach(function (s) { o.clearRect(s.box.x, s.box.y, s.box.width, s.box.height); });
      ctx.drawImage(off, 0, 0);
    }

    /** Every annotation of a step, in the server's order: the spotlights' shade and outlines first, then the rest. */
    function drawAll(ctx, annotations, imageWidth, imageHeight) {
      const spotlights = annotations.filter(function (a) { return a.kind === 'Spotlight'; });
      drawShade(ctx, spotlights, imageWidth, imageHeight);
      spotlights.concat(annotations.filter(function (a) { return a.kind !== 'Spotlight'; })).forEach(function (a) {
        draw(ctx, a, imageWidth, imageHeight);
      });
    }

    /** The area an annotation covers, in image pixels: what the editor selects and moves. */
    function bounds(ctx, a, imageWidth, imageHeight) {
      const u = unit(imageWidth, imageHeight);
      if (a.kind === 'Text') {
        const l = label(ctx, a, u, imageWidth);
        return { x: l.left, y: l.top, width: l.width, height: l.height };
      }

      if (a.kind === 'Badge') {
        const r = u * style.badgeScale[a.size || 'Medium'] / 2;
        return { x: a.points[0].x - r, y: a.points[0].y - r, width: 2 * r, height: 2 * r };
      }

      if (a.box) {
        return { x: a.box.x, y: a.box.y, width: a.box.width, height: a.box.height };
      }

      const xs = a.points.map(function (p) { return p.x; });
      const ys = a.points.map(function (p) { return p.y; });
      const minX = Math.min.apply(null, xs);
      const minY = Math.min.apply(null, ys);
      return { x: minX, y: minY, width: Math.max(1, Math.max.apply(null, xs) - minX), height: Math.max(1, Math.max.apply(null, ys) - minY) };
    }

    return {
      style: style,
      unit: unit,
      draw: draw,
      drawShade: drawShade,
      drawAll: drawAll,
      bounds: bounds,
      textOn: textOn,
      ready: function () {
        return document.fonts ? document.fonts.load(font(24)) : Promise.resolve();
      }
    };
  }

  window.nabu.annotations = { create: create, textOn: textOn };
})();
