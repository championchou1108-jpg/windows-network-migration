function FindProxyForURL(url, host) {
    host = String(host || '').toLowerCase().replace(/\.$/, '');

    var openaiDomains = [
        'chatgpt.com',
        'openai.com',
        'oaistatic.com',
        'oaiusercontent.com',
        'oaistatsig.com',
        'openaimerge.com'
    ];
    var serviceHosts = [
        'challenges.cloudflare.com',
        'cdn.workos.com',
        'forwarder.workos.com',
        'frontend-apps-multi-region.workos.com',
        'images.workoscdn.com',
        'setup.workos.com',
        'workos.imgix.net',
        'o207216.ingest.sentry.io',
        'o33249.ingest.us.sentry.io'
    ];
    var proxy = 'PROXY 127.0.0.1:7890; DIRECT';


    var tiktokDirectDomains = [
        'ads.tiktok.com',
        'business.tiktok.com',
        'business-sso.tiktok.com',
        'analytics.tiktok.com',
        'lf-tt4b.tiktokcdn.com',
        'ttadsmanager.com',
        'tiktokforbusiness.com'
    ];
    var tiktokProxyDomains = [
        'tiktok.com',
        'tiktokcdn.com',
        'tiktokcdn-us.com',
        'tiktokv.com',
        'tiktokv.us',
        'ttwstatic.com',
        'ttlivecdn.com'
    ];

    function matchesAnyDomain(domains) {
        for (var k = 0; k < domains.length; k++) {
            var name = domains[k];
            var suffix = '.' + name;
            if (host === name || host.slice(-suffix.length) === suffix) {
                return true;
            }
        }
        return false;
    }

    if (matchesAnyDomain(tiktokDirectDomains) || /(^|\.)ads-[a-z0-9-]+\.tiktok\.com$/.test(host)) {
        return 'DIRECT';
    }
    if (matchesAnyDomain(tiktokProxyDomains)) {
        return 'DIRECT';
    }

    for (var i = 0; i < openaiDomains.length; i++) {
        var domain = openaiDomains[i];
        var suffix = '.' + domain;
        if (host === domain || host.slice(-suffix.length) === suffix) {
            return proxy;
        }
    }
    for (var j = 0; j < serviceHosts.length; j++) {
        if (host === serviceHosts[j]) {
            return proxy;
        }
    }
    return 'DIRECT';
}
