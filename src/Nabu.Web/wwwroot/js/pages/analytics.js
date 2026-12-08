// ANL-01 (ADR 0063): the views-per-day chart of a report, drawn with Chart.js from the figures the page carries. One
// series, so no legend; thin columns with rounded tops on one baseline; a hairline grid; a tooltip on hover anywhere
// over a day. The table under the chart holds the same figures, for keyboards and screen readers.
(function () {
  'use strict';

  const canvas = document.getElementById('views-chart');
  if (!canvas || !window.Chart) {
    return;
  }

  const t = window.nabu.t;
  const days = JSON.parse(canvas.getAttribute('data-days') || '[]');
  const styles = window.getComputedStyle(document.documentElement);
  const colour = function (name, fallback) {
    return styles.getPropertyValue(name).trim() || fallback;
  };
  const accent = colour('--bs-primary', '#0d6efd');
  const reduceMotion = window.matchMedia('(prefers-reduced-motion: reduce)').matches;
  const locale = window.nabu.culture;
  const number = function (value) { return window.nabu.formatNumber(value); };

  /* eslint-disable no-new */
  new window.Chart(canvas, {
    type: 'bar',
    data: {
      labels: days.map(function (d) { return d.label; }),
      datasets: [{
        data: days.map(function (d) { return d.views; }),
        backgroundColor: accent,
        hoverBackgroundColor: colour('--bs-primary-text-emphasis', accent),
        borderRadius: { topLeft: 4, topRight: 4, bottomLeft: 0, bottomRight: 0 },
        borderSkipped: false,
        maxBarThickness: 24,
        barPercentage: 0.8,
        categoryPercentage: 0.9
      }]
    },
    options: {
      locale: locale,
      maintainAspectRatio: false,
      animation: reduceMotion ? false : { duration: 300 },
      interaction: { mode: 'index', intersect: false },
      plugins: {
        legend: { display: false },
        tooltip: {
          displayColors: false,
          backgroundColor: colour('--bs-body-bg', '#fff'),
          titleColor: colour('--bs-secondary-color', '#6c757d'),
          bodyColor: colour('--bs-body-color', '#212529'),
          borderColor: colour('--bs-border-color', '#dee2e6'),
          borderWidth: 1,
          bodyFont: { weight: '600' },
          callbacks: {
            title: function (items) { return days[items[0].dataIndex].label; },
            label: function (item) {
              const day = days[item.dataIndex];
              return [
                day.views === 1 ? t('1 view') : t('{0} views', number(day.views)),
                day.visitors === 1 ? t('1 unique viewer') : t('{0} unique viewers', number(day.visitors))
              ];
            }
          }
        }
      },
      scales: {
        x: {
          grid: { display: false },
          border: { color: colour('--bs-border-color', '#dee2e6') },
          ticks: { color: colour('--bs-secondary-color', '#6c757d'), maxRotation: 0, autoSkip: true, maxTicksLimit: 8 }
        },
        y: {
          beginAtZero: true,
          border: { display: false },
          grid: { color: colour('--bs-border-color-translucent', 'rgba(0,0,0,.175)'), lineWidth: 1 },
          ticks: { color: colour('--bs-secondary-color', '#6c757d'), precision: 0, maxTicksLimit: 5 }
        }
      }
    }
  });
})();
