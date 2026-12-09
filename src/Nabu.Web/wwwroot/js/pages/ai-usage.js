// AI-07 (ADR 0062): the workspace's AI tokens per day, drawn with Chart.js from the figures the page carries, as the
// analytics chart is: one series, no legend, a tooltip on hover anywhere over a day. The table of the latest calls
// under it says more, for keyboards and screen readers.
(function () {
  'use strict';

  const canvas = document.getElementById('ai-chart');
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
  const number = function (value) { return window.nabu.formatNumber(value); };

  /* eslint-disable no-new */
  new window.Chart(canvas, {
    type: 'bar',
    data: {
      labels: days.map(function (d) { return d.label; }),
      datasets: [{
        data: days.map(function (d) { return d.tokens; }),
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
      locale: window.nabu.culture,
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
                t('{0} tokens', number(day.tokens)),
                day.calls === 1 ? t('1 call') : t('{0} calls', number(day.calls))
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
